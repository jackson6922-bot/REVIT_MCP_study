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
        #region 軸線視圖端點與軸頭 (set_grid_view_ends)

        /// <summary>
        /// 在指定視圖內設定軸線的 2D 端點（視圖專屬範圍）與兩端軸頭顯示；不改軸線的模型端點與類型。
        /// 參數：
        ///   viewIds[]  （必填）平面視圖 Id
        ///   items[]    { gridId, startMm:[x,y]?, endMm:[x,y]?, showStart:bool?, showEnd:bool? }
        ///              start／end＝模型曲線的起點／終點（軸頭用 DatumEnds.End0／End1）；視圖 2D 曲線方向可能相反，已依距離對應；新端點必須共線
        ///   dryRun     預設 true：只回報各視圖目前的 2D 端點、範圍類型與軸頭，不修改
        /// </summary>
        private object SetGridViewEnds(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            var viewIds = (parameters["viewIds"] as JArray ?? new JArray()).Select(x => x.Value<IdType>()).ToList();
            var items = parameters["items"] as JArray ?? new JArray();
            if (viewIds.Count == 0) throw new Exception("viewIds 不可為空");
            if (items.Count == 0) throw new Exception("items 不可為空");

            var views = new List<View>();
            foreach (var vid in viewIds)
            {
                var v = doc.GetElement(new ElementId(vid)) as View;
                if (v == null || v.IsTemplate) throw new Exception($"找不到視圖 {vid}");
                if (v.ViewType != ViewType.FloorPlan && v.ViewType != ViewType.CeilingPlan && v.ViewType != ViewType.EngineeringPlan && v.ViewType != ViewType.AreaPlan)
                    throw new Exception($"視圖 {v.Name} 不是平面視圖（{v.ViewType}）");
                views.Add(v);
            }
            var grids = new List<Tuple<Grid, JObject>>();
            foreach (JObject it in items)
            {
                var g = doc.GetElement(new ElementId(it["gridId"].Value<IdType>())) as Grid;
                if (g == null) throw new Exception($"找不到軸線 {it["gridId"]}");
                if (!(g.Curve is Line)) throw new Exception($"軸線 {g.Name} 不是直線");
                grids.Add(Tuple.Create(g, it));
            }

            var before = new List<object>();
            foreach (var v in views) foreach (var t in grids) before.Add(GveState(t.Item1, v));
            if (dryRun)
                return new { Success = true, DryRun = true, Message = "只讀：未修改", Before = before };

            var changed = new List<object>();
            using (Transaction tr = new Transaction(doc, "設定軸線視圖端點與軸頭"))
            {
                tr.Start();
                foreach (var v in views)
                {
                    foreach (var t in grids)
                    {
                        Grid g = t.Item1; JObject it = t.Item2;
                        bool moveEnds = it["startMm"] != null || it["endMm"] != null;
                        if (moveEnds)
                        {
                            g.SetDatumExtentType(DatumEnds.End0, v, DatumExtentType.ViewSpecific);
                            g.SetDatumExtentType(DatumEnds.End1, v, DatumExtentType.ViewSpecific);
                            var curves = g.GetCurvesInView(DatumExtentType.ViewSpecific, v);
                            if (curves == null || curves.Count == 0) throw new Exception($"軸線 {g.Name} 在視圖 {v.Name} 無 2D 曲線");
                            // start／end 一律指「模型曲線」的起點／終點；視圖 2D 曲線方向可能相反，依距離對應
                            XYZ v0 = curves[0].GetEndPoint(0), v1 = curves[0].GetEndPoint(1);
                            XYZ ms = g.Curve.GetEndPoint(0);
                            bool rev = GveD2(v1, ms) < GveD2(v0, ms);
                            XYZ pS = rev ? v1 : v0, pE = rev ? v0 : v1;
                            XYZ nS = it["startMm"] != null ? GvePt(it["startMm"], pS.Z) : pS;
                            XYZ nE = it["endMm"] != null ? GvePt(it["endMm"], pE.Z) : pE;
                            XYZ n0 = rev ? nE : nS, n1 = rev ? nS : nE;   // 保持原 2D 曲線方向
                            // 共線檢查：新端點到原軸線（無限延伸）的距離 ≤ 1 mm
                            Line model = (Line)g.Curve;
                            foreach (var q in new[] { n0, n1 })
                            {
                                XYZ a = model.GetEndPoint(0), dir = model.Direction;
                                XYZ w = new XYZ(q.X - a.X, q.Y - a.Y, 0);
                                double off = Math.Abs(w.X * dir.Y - w.Y * dir.X) * 304.8;
                                if (off > 1.0) throw new Exception($"軸線 {g.Name} 新端點偏離軸線 {off:F1} mm（必須共線）");
                            }
                            g.SetCurveInView(DatumExtentType.ViewSpecific, v, Line.CreateBound(n0, n1));
                        }
                        if (it["showStart"] != null) { if (it["showStart"].Value<bool>()) g.ShowBubbleInView(DatumEnds.End0, v); else g.HideBubbleInView(DatumEnds.End0, v); }
                        if (it["showEnd"] != null) { if (it["showEnd"].Value<bool>()) g.ShowBubbleInView(DatumEnds.End1, v); else g.HideBubbleInView(DatumEnds.End1, v); }
                    }
                }
                tr.Commit();
            }
            var after = new List<object>();
            foreach (var v in views) foreach (var t in grids) after.Add(GveState(t.Item1, v));
            return new { Success = true, DryRun = false, Before = before, After = after };
        }

        private static double GveD2(XYZ a, XYZ b) { double dx = a.X - b.X, dy = a.Y - b.Y; return dx * dx + dy * dy; }

        private static XYZ GvePt(JToken p, double z)
        {
            var a = (JArray)p;
            return new XYZ(a[0].Value<double>() / 304.8, a[1].Value<double>() / 304.8, z);
        }

        private static object GveState(Grid g, View v)
        {
            Func<XYZ, double[]> mm = p => new[] { Math.Round(p.X * 304.8, 1), Math.Round(p.Y * 304.8, 1) };
            var mc = g.Curve;
            object viewCurve = null;
            try
            {
                var c = g.GetCurvesInView(DatumExtentType.ViewSpecific, v);
                if (c != null && c.Count > 0)
                {
                    XYZ v0 = c[0].GetEndPoint(0), v1 = c[0].GetEndPoint(1); XYZ ms = mc.GetEndPoint(0);
                    bool rev = GveD2(v1, ms) < GveD2(v0, ms);
                    viewCurve = new { Start = mm(rev ? v1 : v0), End = mm(rev ? v0 : v1), ViewCurveReversed = rev };
                }
            }
            catch { }
            return new
            {
                View = v.Name, ViewId = TbId(v.Id), Grid = g.Name, GridId = TbId(g.Id),
                ModelStart = mm(mc.GetEndPoint(0)), ModelEnd = mm(mc.GetEndPoint(1)),
                ViewCurve = viewCurve,
                StartExtent = g.GetDatumExtentTypeInView(DatumEnds.End0, v).ToString(),
                EndExtent = g.GetDatumExtentTypeInView(DatumEnds.End1, v).ToString(),
                StartBubble = g.IsBubbleVisibleInView(DatumEnds.End0, v),
                EndBubble = g.IsBubbleVisibleInView(DatumEnds.End1, v)
            };
        }

        #endregion
    }
}
