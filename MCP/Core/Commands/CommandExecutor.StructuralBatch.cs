using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        #region 結構批次建立（可開孔樓板、牆、矩形混凝土樑）

        private const double SbMm = 304.8;

        private static double SbNum(JToken item, string key)
        {
            double? v = item?[key]?.Value<double?>();
            if (v == null || double.IsNaN(v.Value) || double.IsInfinity(v.Value))
                throw new ArgumentException($"缺少或無效的數值: {key}");
            return v.Value;
        }

        private static JArray SbItems(JObject parameters, string key)
        {
            if (!(parameters[key] is JArray items) || items.Count == 0)
                throw new ArgumentException($"請提供 {key} 陣列");
            return items;
        }

        /// <summary>樓層名稱必須完全相符且唯一，不做退路。</summary>
        private static Level SbLevel(Document doc, string name)
        {
            var hits = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .Where(l => l.Name == name).ToList();
            if (hits.Count != 1) throw new ArgumentException($"樓層名稱必須唯一且存在: {name}");
            return hits[0];
        }

        private static CurveLoop SbLoop(JToken token)
        {
            if (!(token is JArray pts) || pts.Count < 3)
                throw new ArgumentException("邊界至少需要 3 個點");
            var p = pts.Select(t => new XYZ(SbNum(t, "x") / SbMm, SbNum(t, "y") / SbMm, 0)).ToList();
            var loop = new CurveLoop();
            for (int i = 0; i < p.Count; i++)
                loop.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
            return loop;
        }

        /// <summary>記錄所有訊息；警告略過，錯誤則回滾整筆交易。</summary>
        private sealed class SbFailureCollector : IFailuresPreprocessor
        {
            private readonly List<string> _messages;

            public SbFailureCollector(List<string> messages)
            {
                _messages = messages;
            }

            public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
            {
                bool hasError = false;
                foreach (FailureMessageAccessor f in failuresAccessor.GetFailureMessages())
                {
                    FailureSeverity severity = f.GetSeverity();
                    _messages.Add($"{severity}: {f.GetDescriptionText()}");
                    if (severity == FailureSeverity.Warning) failuresAccessor.DeleteWarning(f);
                    else hasError = true;
                }
                return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        /// <summary>整批同一交易：任一筆失敗即全部回滾。警告記錄後略過。</summary>
        private static List<string> SbRun(Document doc, string name, Action body)
        {
            var messages = new List<string>();
            using (var trans = new Transaction(doc, name))
            {
                trans.Start();
                var options = trans.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new SbFailureCollector(messages));
                options.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(options);
                body();
                TransactionStatus status = trans.Commit();
                if (status != TransactionStatus.Committed)
                    throw new Exception($"整批已回滾（{status}）：{string.Join("；", messages.Distinct())}");
            }
            return messages;
        }

        private object CreateFloorsBatch(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var created = new List<Floor>();
            var messages = SbRun(doc, "批次建立樓板", () =>
            {
                foreach (JToken it in SbItems(parameters, "floors"))
                {
                    string typeName = it["floorType"]?.Value<string>();
                    var types = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                        .Where(t => t.Name == typeName && !t.IsFoundationSlab).ToList();
                    if (types.Count != 1) throw new ArgumentException($"樓板類型必須唯一且存在: {typeName}");

                    var loops = new List<CurveLoop> { SbLoop(it["points"]) };
                    if (it["holes"] is JArray holes) loops.AddRange(holes.Select(SbLoop));

                    Floor floor = Floor.Create(doc, loops, types[0].Id, SbLevel(doc, it["levelName"]?.Value<string>()).Id);
                    double offset = it["offset"]?.Value<double>() ?? 0;
                    if (offset != 0) floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(offset / SbMm);
                    created.Add(floor);
                }
            });
            return new
            {
                Created = created.Count,
                Floors = created.Select(f => new
                {
                    ElementId = f.Id.GetIdValue(),
                    Type = f.Name,
                    AreaM2 = Math.Round((f.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0) * 0.09290304, 2)
                }).ToList(),
                Warnings = messages.GroupBy(m => m).Select(g => new { Message = g.Key, Count = g.Count() }).ToList()
            };
        }

        private object CreateWallsBatch(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var created = new List<Wall>();
            var messages = SbRun(doc, "批次建立牆", () =>
            {
                foreach (JToken it in SbItems(parameters, "walls"))
                {
                    string typeName = it["wallType"]?.Value<string>();
                    var types = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                        .Where(t => t.Name == typeName && t.Kind == WallKind.Basic).ToList();
                    if (types.Count != 1) throw new ArgumentException($"基本牆類型必須唯一且存在: {typeName}");

                    Level bottom = SbLevel(doc, it["levelName"]?.Value<string>());
                    string topName = it["topLevelName"]?.Value<string>();
                    Level top = topName == null ? null : SbLevel(doc, topName);
                    double height = top != null ? top.Elevation - bottom.Elevation : SbNum(it, "height") / SbMm;
                    if (height <= 0) throw new ArgumentException("牆高必須大於零");

                    var line = Line.CreateBound(
                        new XYZ(SbNum(it, "startX") / SbMm, SbNum(it, "startY") / SbMm, bottom.Elevation),
                        new XYZ(SbNum(it, "endX") / SbMm, SbNum(it, "endY") / SbMm, bottom.Elevation));
                    Wall wall = Wall.Create(doc, line, types[0].Id, bottom.Id, height, 0, false,
                        it["structural"]?.Value<bool>() ?? false);
                    wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM).Set(0);
                    if (top != null) wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(top.Id);
                    created.Add(wall);
                }
            });
            return new
            {
                Created = created.Count,
                ElementIds = created.Select(w => w.Id.GetIdValue()).ToList(),
                Warnings = messages.GroupBy(m => m).Select(g => new { Message = g.Key, Count = g.Count() }).ToList()
            };
        }

        /// <summary>
        /// 批次建立矩形樑。族群不在專案時由 familyPath 載入；依寬深複製類型（參數 b / h，公釐）。
        /// 樑頂對齊樓層標高 + topOffset。
        /// </summary>
        private object CreateBeamsBatch(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string familyPath = parameters["familyPath"]?.Value<string>();
            string familyName = parameters["familyName"]?.Value<string>()
                ?? System.IO.Path.GetFileNameWithoutExtension(familyPath ?? "");
            if (string.IsNullOrEmpty(familyName)) throw new ArgumentException("請提供 familyName 或 familyPath");

            var created = new List<FamilyInstance>();
            var messages = SbRun(doc, "批次建立樑", () =>
            {
                Family family = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                    .FirstOrDefault(f => f.Name == familyName);
                if (family == null)
                {
                    if (!System.IO.File.Exists(familyPath)) throw new ArgumentException($"專案沒有族群 {familyName}，且找不到檔案: {familyPath}");
                    if (!doc.LoadFamily(familyPath, out family) || family == null) throw new Exception($"載入族群失敗: {familyPath}");
                }
                if (family.FamilyCategory?.Id.GetIdValue() != (int)BuiltInCategory.OST_StructuralFraming)
                    throw new ArgumentException($"{familyName} 不是結構構架族群");

                var symbols = family.GetFamilySymbolIds().Select(id => (FamilySymbol)doc.GetElement(id)).ToList();
                foreach (JToken it in SbItems(parameters, "beams"))
                {
                    double b = SbNum(it, "width"), h = SbNum(it, "depth");
                    if (b <= 0 || h <= 0) throw new ArgumentException("樑寬與樑深必須大於零");
                    string typeName = $"{b / 10:0.#}x{h / 10:0.#}";
                    FamilySymbol symbol = symbols.FirstOrDefault(s => s.Name == typeName);
                    if (symbol == null)
                    {
                        symbol = (FamilySymbol)symbols[0].Duplicate(typeName);
                        Parameter pb = symbol.LookupParameter("b"), ph = symbol.LookupParameter("h");
                        if (pb == null || ph == null) throw new Exception($"族群 {familyName} 沒有 b / h 類型參數");
                        pb.Set(b / SbMm);
                        ph.Set(h / SbMm);
                        symbols.Add(symbol);
                    }
                    if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }

                    Level level = SbLevel(doc, it["levelName"]?.Value<string>());
                    double z = level.Elevation + (it["topOffset"]?.Value<double>() ?? 0) / SbMm;
                    var line = Line.CreateBound(
                        new XYZ(SbNum(it, "startX") / SbMm, SbNum(it, "startY") / SbMm, z),
                        new XYZ(SbNum(it, "endX") / SbMm, SbNum(it, "endY") / SbMm, z));
                    FamilyInstance beam = doc.Create.NewFamilyInstance(line, symbol, level, StructuralType.Beam);
                    string mark = it["mark"]?.Value<string>();
                    if (!string.IsNullOrEmpty(mark)) beam.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(mark);
                    created.Add(beam);
                }
            });
            return new
            {
                Created = created.Count,
                ElementIds = created.Select(x => x.Id.GetIdValue()).ToList(),
                Types = created.GroupBy(x => x.Name).Select(g => new { Type = g.Key, Count = g.Count() }).ToList(),
                Warnings = messages.GroupBy(m => m).Select(g => new { Message = g.Key, Count = g.Count() }).ToList()
            };
        }

        #endregion
    }
}
