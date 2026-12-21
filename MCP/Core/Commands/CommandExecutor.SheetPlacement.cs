using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        #region 視圖放置到圖紙 / 圖紙清單

        /// <summary>
        /// 批次把視圖（平面、立面、剖面、圖例、草圖、3D）與明細表放到圖紙。
        /// placements: [{ sheetNumber|sheetId, viewName|viewId, x?, y?（圖紙座標 mm，視埠中心）, scale? }]
        /// 未給 x/y 的項目在圖框範圍內依格狀自動排版。
        /// </summary>
        private object PlaceViewsOnSheets(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var arr = parameters["placements"] as JArray;
            if (arr == null || arr.Count == 0)
                throw new Exception("請提供 placements（[{ sheetNumber, viewName, x?, y?, scale? }]）");
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && !(v is ViewSheet)).ToList();

            var items = new List<Tuple<JToken, ViewSheet, View>>();
            foreach (var t in arr)
            {
                ViewSheet sh = null; View v = null;
                if (t["sheetId"] != null) sh = doc.GetElement(t["sheetId"].Value<IdType>().ToElementId()) as ViewSheet;
                else if (t["sheetNumber"] != null) { string n = t["sheetNumber"].Value<string>(); sh = sheets.FirstOrDefault(s => s.SheetNumber == n); }
                if (t["viewId"] != null) v = doc.GetElement(t["viewId"].Value<IdType>().ToElementId()) as View;
                else if (t["viewName"] != null) { string n = t["viewName"].Value<string>(); v = views.FirstOrDefault(x => x.Name == n); }
                items.Add(Tuple.Create(t, sh, v));
            }

            var results = new List<object>();
            int ok = 0;
            using (Transaction tr = new Transaction(doc, "放置視圖到圖紙"))
            {
                tr.Start();
                foreach (var g in items.GroupBy(i => i.Item2 == null ? "?" : i.Item2.Id.ToString()))
                {
                    var list = g.ToList();
                    ViewSheet sheet = list[0].Item2;
                    // usable area = title block box minus margins (right / bottom title panel)
                    double x0 = 0.03, y0 = 0.05, x1 = 0.80, y1 = 0.57;
                    if (sheet != null)
                    {
                        Element tb = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).FirstElement();
                        BoundingBoxXYZ bb = tb?.get_BoundingBox(sheet);
                        if (bb != null)
                        {
                            double w = bb.Max.X - bb.Min.X, h = bb.Max.Y - bb.Min.Y;
                            x0 = bb.Min.X + 0.04 * w; x1 = bb.Max.X - 0.20 * w;
                            y0 = bb.Min.Y + 0.08 * h; y1 = bb.Max.Y - 0.05 * h;
                        }
                        else { x0 /= 0.3048; y0 /= 0.3048; x1 /= 0.3048; y1 /= 0.3048; }
                    }
                    int n = list.Count(i => i.Item1["x"] == null || i.Item1["y"] == null);
                    int cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(n)));
                    int rows = Math.Max(1, (int)Math.Ceiling(n / (double)cols));
                    int k = 0;
                    foreach (var it in list)
                    {
                        JToken t = it.Item1; View view = it.Item3;
                        string sheetNo = sheet?.SheetNumber ?? t["sheetNumber"]?.Value<string>();
                        string viewName = view?.Name ?? t["viewName"]?.Value<string>();
                        try
                        {
                            if (sheet == null) throw new Exception("找不到圖紙");
                            if (view == null) throw new Exception("找不到視圖");
                            if (t["scale"] != null && !(view is ViewSchedule))
                            {
                                try { view.Scale = t["scale"].Value<int>(); } catch { /* 視圖受樣板鎖定比例時略過 */ }
                            }
                            XYZ p;
                            if (t["x"] != null && t["y"] != null)
                                p = new XYZ(t["x"].Value<double>() / 304.8, t["y"].Value<double>() / 304.8, 0);
                            else
                            {
                                int col = k % cols, row = k / cols; k++;
                                p = new XYZ(x0 + (col + 0.5) * (x1 - x0) / cols, y1 - (row + 0.5) * (y1 - y0) / rows, 0);
                            }
                            object id;
                            string kind;
                            if (view is ViewSchedule vs)
                            {
                                ScheduleSheetInstance inst = ScheduleSheetInstance.Create(doc, sheet.Id, vs.Id, p);
                                id = inst.Id.GetIdValue(); kind = "Schedule";
                            }
                            else
                            {
                                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
                                    throw new Exception("此視圖無法放到該圖紙（可能已放在其他圖紙，或視圖類型不支援）");
                                // 空白視圖時 Viewport.Create 不丟例外，而是回傳 null
                                Viewport vp = Viewport.Create(doc, sheet.Id, view.Id, p)
                                    ?? throw new Exception("Revit 未建立視埠：這個視圖可能是空白的（沒有任何可見內容）");
                                id = vp.Id.GetIdValue(); kind = "Viewport";
                            }
                            ok++;
                            results.Add(new { Sheet = sheetNo, View = viewName, Kind = kind, ElementId = id, Success = true });
                        }
                        catch (Exception ex)
                        {
                            results.Add(new { Sheet = sheetNo, View = viewName, Success = false, Error = ex.Message });
                        }
                    }
                }
                if (dryRun) tr.RollBack(); else tr.Commit();
            }
            return new { Total = items.Count, SuccessCount = ok, FailureCount = items.Count - ok, DryRun = dryRun, Results = results };
        }

        /// <summary>
        /// 建立圖紙清單（Sheet List）明細表，欄位依名稱加入並以第一欄排序。
        /// </summary>
        private object CreateSheetListSchedule(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string name = parameters["name"]?.Value<string>() ?? "圖說明細表";
            var fields = (parameters["fields"] as JArray)?.Select(x => x.Value<string>()).ToList()
                         ?? new List<string> { "Sheet Number", "Sheet Name" };
            using (Transaction tr = new Transaction(doc, "建立圖紙清單明細表"))
            {
                tr.Start();
                ViewSchedule vs = ViewSchedule.CreateSheetList(doc);
                vs.Name = name;
                ScheduleDefinition def = vs.Definition;
                var schedulable = def.GetSchedulableFields();
                var added = new List<string>(); var missing = new List<string>();
                ScheduleFieldId first = null;
                foreach (string f in fields)
                {
                    SchedulableField m = schedulable.FirstOrDefault(s => s.GetName(doc) == f);
                    if (m == null) { missing.Add(f); continue; }
                    ScheduleField fld = def.AddField(m);
                    if (first == null) first = fld.FieldId;
                    added.Add(f);
                }
                if (first != null) def.AddSortGroupField(new ScheduleSortGroupField(first, ScheduleSortOrder.Ascending));
                tr.Commit();
                return new
                {
                    ElementId = vs.Id.GetIdValue(),
                    Name = vs.Name,
                    AddedFields = added,
                    MissingFields = missing,
                    AvailableFields = missing.Count > 0 ? schedulable.Select(s => s.GetName(doc)).ToList() : null
                };
            }
        }

        #endregion
    }
}
