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
        #region 樓板形狀編輯（Add Point / Modify Sub Elements）

        /// <summary>
        /// edit_floor_shape：以 SlabShapeEditor 對樓板加點並修改子元素高程。
        /// floorId, points: [{ x, y, z }]（mm，模型座標，z 為絕對高程＝相對內部原點），
        /// boundary: "idw"（預設，既有邊界頂點以 points 反距離加權內插）| "none",
        /// idwK（預設 6）, idwPower（預設 2）, insideOnly（預設 true，只加樓板範圍內的點）,
        /// reset（預設 false，先 ResetSlabShape）, dryRun（預設 false）。
        /// 修改量以「相對樓板原頂面」之偏移寫入 ModifySubElement；加點用 AddPoints 後再逐點校正。
        /// </summary>
        private object EditFloorShape(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            IdType fid = parameters["floorId"]?.Value<IdType>() ?? 0;
            var floor = doc.GetElement(new ElementId(fid)) as Floor;
            if (floor == null) throw new Exception($"找不到樓板 ID: {fid}");
            var arr = parameters["points"] as JArray;
            if (arr == null || arr.Count == 0) throw new Exception("請提供 points（[{x,y,z}] mm）");
            string boundary = parameters["boundary"]?.Value<string>() ?? "idw";
            int k = parameters["idwK"]?.Value<int>() ?? 6;
            double pw = parameters["idwPower"]?.Value<double>() ?? 2.0;
            bool insideOnly = parameters["insideOnly"]?.Value<bool>() ?? true;
            bool reset = parameters["reset"]?.Value<bool>() ?? false;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            double mm(double v) => UnitUtils.ConvertToInternalUnits(v, UnitTypeId.Millimeters);
            double toMm(double v) => UnitUtils.ConvertFromInternalUnits(v, UnitTypeId.Millimeters);

            var pts = arr.Select(t => new XYZ(mm(t["x"].Value<double>()), mm(t["y"].Value<double>()), mm(t["z"].Value<double>()))).ToList();

            // 原頂面高程（未編輯形狀時的頂面）：樓層高程 + 自樓層偏移
            var level = doc.GetElement(floor.LevelId) as Level;
            double offsetParam = floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.AsDouble() ?? 0;
            double topZ = (level?.Elevation ?? 0) + offsetParam;

            // 樓板外框（取頂面投影 = 草圖外圈）用於 insideOnly 篩選
            var outline = new List<XYZ>();
            var sketch = doc.GetElement(floor.SketchId) as Sketch;
            if (sketch != null && sketch.Profile.Size > 0)
            {
                CurveArray loop0 = null; double best = -1;
                foreach (CurveArray ca in sketch.Profile)
                {
                    var p = new List<XYZ>(); foreach (Curve c in ca) p.Add(c.GetEndPoint(0));
                    double a = Math.Abs(Area2D(p)); if (a > best) { best = a; loop0 = ca; outline = p; }
                }
            }
            var use = insideOnly && outline.Count >= 3 ? pts.Where(p => PointInPoly2D(outline, p)).ToList() : pts;

            double Idw(XYZ q)
            {
                var near = pts.Select(p => new { p, d = Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y)) })
                              .OrderBy(o => o.d).Take(Math.Max(1, k)).ToList();
                if (near[0].d < 1e-6) return near[0].p.Z;
                double sw = 0, sz = 0; foreach (var o in near) { double w = 1.0 / Math.Pow(o.d, pw); sw += w; sz += w * o.p.Z; }
                return sz / sw;
            }

            var report = new Dictionary<string, object>
            {
                ["floorId"] = fid, ["level"] = level?.Name, ["topZmm"] = Math.Round(toMm(topZ)), ["pointsGiven"] = pts.Count, ["pointsInside"] = use.Count,
                ["outlineVertices"] = outline.Count
            };
            if (dryRun)
            {
                report["boundaryPlan"] = outline.Select(v => new { x = Math.Round(toMm(v.X)), y = Math.Round(toMm(v.Y)), z = Math.Round(toMm(Idw(v))) }).ToList();
                report["dryRun"] = true; return report;
            }

            using (var t = new Transaction(doc, "AI: 樓板形狀編輯（加點／修改子元素）"))
            {
                t.Start();
                var ed = floor.GetSlabShapeEditor();
                if (ed == null || !ed.IsValidObject) throw new Exception("此樓板沒有可用的 SlabShapeEditor");
                if (reset && ed.IsEnabled) { ed.ResetSlabShape(); doc.Regenerate(); }
                if (!ed.IsEnabled) { ed.Enable(); doc.Regenerate(); }

                int bMod = 0, added = 0, fixedAfterAdd = 0; var errs = new List<string>();
                // 1) Modify Sub Elements：既有頂點（含邊界角點）以 IDW 高程
                if (boundary == "idw")
                {
                    foreach (SlabShapeVertex v in ed.SlabShapeVertices)
                    {
                        try { ed.ModifySubElement(v, Idw(v.Position) - topZ); bMod++; }
                        catch (Exception ex) { errs.Add("vertex: " + ex.Message); }
                    }
                    doc.Regenerate();
                }
                // 2) Add Point：竣工圖高程點
                var tol = mm(50);
                var existing = new List<XYZ>(); foreach (SlabShapeVertex v in ed.SlabShapeVertices) existing.Add(v.Position);
                var toAdd = use.Where(p => !existing.Any(e => Math.Abs(e.X - p.X) < tol && Math.Abs(e.Y - p.Y) < tol)).ToList();
                if (toAdd.Count > 0)
                {
                    try { ed.AddPoints(toAdd); added = toAdd.Count; } catch (Exception ex) { errs.Add("AddPoints: " + ex.Message); }
                    doc.Regenerate();
                }
                // 3) 逐點校正：凡位於指定點位的頂點，高程一律設為指定值（不論 AddPoints 的 Z 語意）
                foreach (SlabShapeVertex v in ed.SlabShapeVertices)
                {
                    var q = use.FirstOrDefault(p => Math.Abs(p.X - v.Position.X) < tol && Math.Abs(p.Y - v.Position.Y) < tol);
                    if (q == null) continue;
                    if (Math.Abs(v.Position.Z - q.Z) > mm(1)) { try { ed.ModifySubElement(v, q.Z - topZ); fixedAfterAdd++; } catch (Exception ex) { errs.Add("fix: " + ex.Message); } }
                }
                doc.Regenerate();
                t.Commit();

                var after = new List<object>(); double maxErr = 0;
                foreach (SlabShapeVertex v in floor.GetSlabShapeEditor().SlabShapeVertices)
                {
                    var q = use.FirstOrDefault(p => Math.Abs(p.X - v.Position.X) < tol && Math.Abs(p.Y - v.Position.Y) < tol);
                    if (q != null) maxErr = Math.Max(maxErr, Math.Abs(toMm(v.Position.Z - q.Z)));
                    after.Add(new { x = Math.Round(toMm(v.Position.X)), y = Math.Round(toMm(v.Position.Y)), z = Math.Round(toMm(v.Position.Z)), target = q != null });
                }
                report["boundaryModified"] = bMod; report["pointsAdded"] = added; report["correctedAfterAdd"] = fixedAfterAdd;
                report["vertexCount"] = after.Count; report["maxErrorAtTargetsMm"] = Math.Round(maxErr, 1); report["errors"] = errs.Take(10).ToList();
                report["vertices"] = after;
                return report;
            }
        }

        private static double Area2D(List<XYZ> p)
        {
            double s = 0; for (int i = 0; i < p.Count; i++) { var a = p[i]; var b = p[(i + 1) % p.Count]; s += a.X * b.Y - b.X * a.Y; }
            return s / 2;
        }

        private static bool PointInPoly2D(List<XYZ> poly, XYZ q)
        {
            bool c = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                var a = poly[i]; var b = poly[j];
                if (((a.Y > q.Y) != (b.Y > q.Y)) && (q.X < (b.X - a.X) * (q.Y - a.Y) / (b.Y - a.Y + 1e-12) + a.X)) c = !c;
            }
            return c;
        }

        #endregion
    }
}
