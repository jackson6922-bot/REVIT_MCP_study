using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 在交易提交時：刪除所有警告；遇到錯誤則刪除出錯元素（不讓整批回滾），並計數。
    /// </summary>
    internal class MepBatchFailurePreprocessor : IFailuresPreprocessor
    {
        public int Warnings, ErrorsResolved;
        public readonly HashSet<IdType> DeletedIds = new HashSet<IdType>();
        public readonly List<string> ErrorTexts = new List<string>();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            bool deleted = false;
            foreach (var f in a.GetFailureMessages())
            {
                var sev = f.GetSeverity();
                if (sev == FailureSeverity.Warning) { a.DeleteWarning(f); Warnings++; continue; }
                var ids = f.GetFailingElementIds();
                if (ErrorTexts.Count < 20) ErrorTexts.Add(f.GetDescriptionText());
                if (ids != null && ids.Count > 0)
                {
                    try
                    {
                        a.DeleteElements(ids.ToList());
                        foreach (var id in ids) DeletedIds.Add(id.GetIdValue());
                        ErrorsResolved++; deleted = true; continue;
                    }
                    catch { }
                }
                if (f.HasResolutions()) { try { a.ResolveFailure(f); ErrorsResolved++; deleted = true; } catch { } }
            }
            return deleted ? FailureProcessingResult.ProceedWithCommit : FailureProcessingResult.Continue;
        }
    }

    public partial class CommandExecutor
    {
        #region MEP 建立：get_mep_types / create_mep_curves / create_box_elements

        private static Transaction StartMepBatch(Document doc, string name, MepBatchFailurePreprocessor pre)
        {
            var t = new Transaction(doc, name);
            t.Start();
            var o = t.GetFailureHandlingOptions();
            o.SetFailuresPreprocessor(pre);
            o.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(o);
            return t;
        }

        /// <summary>get_mep_types：列出風管/水管/電纜架/導線管類型、機械與管路系統類型、設備族群類型（唯讀）。</summary>
        private object GetMepTypes(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string filter = parameters?["nameFilter"]?.Value<string>();
            bool Match(string n) => string.IsNullOrEmpty(filter) || (n ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

            var ductTypes = new FilteredElementCollector(doc).OfClass(typeof(DuctType)).Cast<DuctType>()
                .Where(x => Match(x.Name)).Select(x => new { Id = x.Id.GetIdValue(), x.Name, Family = x.FamilyName, Shape = x.Shape.ToString() }).ToList();
            var pipeTypes = new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>()
                .Where(x => Match(x.Name)).Select(x => new { Id = x.Id.GetIdValue(), x.Name, Family = x.FamilyName }).ToList();
            var trayTypes = new FilteredElementCollector(doc).OfClass(typeof(CableTrayType)).Cast<CableTrayType>()
                .Where(x => Match(x.Name)).Select(x => new { Id = x.Id.GetIdValue(), x.Name, Family = x.FamilyName }).ToList();
            var conduitTypes = new FilteredElementCollector(doc).OfClass(typeof(ConduitType)).Cast<ConduitType>()
                .Where(x => Match(x.Name)).Select(x => new { Id = x.Id.GetIdValue(), x.Name, Family = x.FamilyName }).ToList();
            var mechSys = new FilteredElementCollector(doc).OfClass(typeof(MechanicalSystemType)).Cast<MechanicalSystemType>()
                .Where(x => Match(x.Name)).Select(x => new { Id = x.Id.GetIdValue(), x.Name, Classification = x.SystemClassification.ToString(), x.Abbreviation }).ToList();
            var pipeSys = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>()
                .Where(x => Match(x.Name)).Select(x => new { Id = x.Id.GetIdValue(), x.Name, Classification = x.SystemClassification.ToString(), x.Abbreviation }).ToList();

            object Syms(BuiltInCategory c) => new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(c).Cast<FamilySymbol>()
                .Where(x => Match(x.FamilyName + " " + x.Name)).Take(300)
                .Select(x => new { Id = x.Id.GetIdValue(), Family = x.FamilyName, x.Name }).ToList();

            return new
            {
                DuctTypes = ductTypes, PipeTypes = pipeTypes, CableTrayTypes = trayTypes, ConduitTypes = conduitTypes,
                MechanicalSystemTypes = mechSys, PipingSystemTypes = pipeSys,
                MechanicalEquipmentSymbols = Syms(BuiltInCategory.OST_MechanicalEquipment),
                ElectricalEquipmentSymbols = Syms(BuiltInCategory.OST_ElectricalEquipment),
                DuctFittingSymbols = Syms(BuiltInCategory.OST_DuctFitting),
                PipeFittingSymbols = Syms(BuiltInCategory.OST_PipeFitting)
            };
        }

        private static ElementId ResolveTypeByName<T>(Document doc, JToken item, string idKey, string nameKey, string what) where T : Element
        {
            if (item[idKey] != null && item[idKey].Type != JTokenType.Null) return item[idKey].Value<IdType>().ToElementId();
            string n = item[nameKey]?.Value<string>();
            if (string.IsNullOrEmpty(n)) throw new Exception($"請提供 {idKey} 或 {nameKey}（{what}）");
            var hits = new FilteredElementCollector(doc).OfClass(typeof(T)).Where(x => x.Name == n).ToList();
            if (hits.Count == 0) throw new Exception($"找不到{what}「{n}」");
            return hits[0].Id;
        }

        private static void SetParamLoose(Element e, string name, JToken v)
        {
            Parameter p = e.LookupParameter(name);
            if (p == null || p.IsReadOnly || v == null || v.Type == JTokenType.Null) return;
            switch (p.StorageType)
            {
                case StorageType.String: p.Set(v.ToString()); break;
                case StorageType.Integer: p.Set(v.Value<int>()); break;
                case StorageType.Double:
                    double d = v.Value<double>();
                    // 長度類參數以 mm 輸入
                    try { if (p.Definition.GetDataType() == SpecTypeId.Length) d = d / 304.8; } catch { }
                    p.Set(d); break;
                case StorageType.ElementId: p.Set(v.Value<IdType>().ToElementId()); break;
            }
        }

        private static void ApplyCommonParams(Element e, JToken it)
        {
            if (it["mark"] != null) e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(it["mark"].ToString());
            if (it["comments"] != null) e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(it["comments"].ToString());
            if (it["params"] is JObject po) foreach (var kv in po) SetParamLoose(e, kv.Key, kv.Value);
        }

        private static JObject MergeDefaults(JObject defaults, JToken it)
        {
            var o = defaults != null ? (JObject)defaults.DeepClone() : new JObject();
            foreach (var kv in (JObject)it)
            {
                if (kv.Key == "params" && o["params"] is JObject dp && kv.Value is JObject ip)
                { foreach (var p in ip) dp[p.Key] = p.Value; }
                else o[kv.Key] = kv.Value;
            }
            return o;
        }

        /// <summary>
        /// create_mep_curves：批次建立 duct / pipe / cable_tray / conduit 直段。
        /// items[{ kind, typeId|typeName, systemTypeId|systemTypeName（duct/pipe）, levelName, start:[x,y,z], end:[x,y,z]（mm，z 為絕對高程）,
        ///         width/height（矩形風管、電纜架 mm）, diameter（圓風管/水管/導線管 mm）, mark, comments, params{} }]
        /// defaults：同欄位，會被 item 覆寫。connectElbows（預設 false）：同批端點重合（tolMm，預設 5）兩兩不平行時加彎頭。
        /// </summary>
        private object CreateMepCurves(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var arr = parameters["items"] as JArray ?? throw new Exception("請提供 items");
            var defaults = parameters["defaults"] as JObject;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool connectElbows = parameters["connectElbows"]?.Value<bool>() ?? false;
            double tol = (parameters["tolMm"]?.Value<double>() ?? 5) / 304.8;
            double minLen = (parameters["minLengthMm"]?.Value<double>() ?? 30) / 304.8;
            bool returnIds = parameters["returnIds"]?.Value<bool>() ?? true;

            var levelCache = new Dictionary<string, Level>();
            Level Lv(string n)
            {
                if (!levelCache.TryGetValue(n, out var l)) { l = FindLevelExact(doc, n) ?? throw new Exception("找不到樓層 " + n); levelCache[n] = l; }
                return l;
            }
            var typeCache = new Dictionary<string, ElementId>();
            ElementId Cached(string key, Func<ElementId> f) { if (!typeCache.TryGetValue(key, out var id)) { id = f(); typeCache[key] = id; } return id; }

            var pre = new MepBatchFailurePreprocessor();
            var created = new List<(int idx, MEPCurve c)>();
            var errors = new List<object>();
            int skippedShort = 0;

            using (Transaction t = StartMepBatch(doc, "批次建立 MEP 直段", pre))
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    try
                    {
                        var it = MergeDefaults(defaults, arr[i]);
                        string kind = (it["kind"]?.Value<string>() ?? "").ToLowerInvariant();
                        XYZ p0 = Mm(it["start"]), p1 = Mm(it["end"]);
                        if (p0.DistanceTo(p1) < minLen) { skippedShort++; continue; }
                        Level lv = Lv(it["levelName"].Value<string>());
                        MEPCurve c;
                        switch (kind)
                        {
                            case "duct":
                                {
                                    var tId = Cached("dt|" + it["typeId"] + "|" + it["typeName"], () => ResolveTypeByName<DuctType>(doc, it, "typeId", "typeName", "風管類型"));
                                    var sId = Cached("ms|" + it["systemTypeId"] + "|" + it["systemTypeName"], () => ResolveTypeByName<MechanicalSystemType>(doc, it, "systemTypeId", "systemTypeName", "風管系統類型"));
                                    c = Duct.Create(doc, sId, tId, lv.Id, p0, p1);
                                    if (it["diameter"] != null) c.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM)?.Set(it["diameter"].Value<double>() / 304.8);
                                    if (it["width"] != null) c.get_Parameter(BuiltInParameter.RBS_CURVE_WIDTH_PARAM)?.Set(it["width"].Value<double>() / 304.8);
                                    if (it["height"] != null) c.get_Parameter(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM)?.Set(it["height"].Value<double>() / 304.8);
                                    break;
                                }
                            case "pipe":
                                {
                                    var tId = Cached("pt|" + it["typeId"] + "|" + it["typeName"], () => ResolveTypeByName<PipeType>(doc, it, "typeId", "typeName", "水管類型"));
                                    var sId = Cached("ps|" + it["systemTypeId"] + "|" + it["systemTypeName"], () => ResolveTypeByName<PipingSystemType>(doc, it, "systemTypeId", "systemTypeName", "管路系統類型"));
                                    c = Pipe.Create(doc, sId, tId, lv.Id, p0, p1);
                                    if (it["diameter"] != null) c.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.Set(it["diameter"].Value<double>() / 304.8);
                                    break;
                                }
                            case "cable_tray":
                                {
                                    var tId = Cached("ct|" + it["typeId"] + "|" + it["typeName"], () => ResolveTypeByName<CableTrayType>(doc, it, "typeId", "typeName", "電纜架類型"));
                                    c = CableTray.Create(doc, tId, p0, p1, lv.Id);
                                    if (it["width"] != null) c.get_Parameter(BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM)?.Set(it["width"].Value<double>() / 304.8);
                                    if (it["height"] != null) c.get_Parameter(BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM)?.Set(it["height"].Value<double>() / 304.8);
                                    break;
                                }
                            case "conduit":
                                {
                                    var tId = Cached("cd|" + it["typeId"] + "|" + it["typeName"], () => ResolveTypeByName<ConduitType>(doc, it, "typeId", "typeName", "導線管類型"));
                                    c = Conduit.Create(doc, tId, p0, p1, lv.Id);
                                    if (it["diameter"] != null) c.get_Parameter(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM)?.Set(it["diameter"].Value<double>() / 304.8);
                                    break;
                                }
                            default: throw new Exception("kind 必須為 duct / pipe / cable_tray / conduit");
                        }
                        ApplyCommonParams(c, it);
                        created.Add((i, c));
                    }
                    catch (Exception ex) { if (errors.Count < 200) errors.Add(new { Index = i, Error = ex.Message }); else errors.Add(null); }
                }
                if (dryRun) t.RollBack(); else t.Commit();
            }

            var alive = dryRun ? new List<(int idx, MEPCurve c)>() : created.Where(x => x.c.IsValidObject).ToList();

            int elbows = 0, elbowFail = 0;
            if (!dryRun && connectElbows && alive.Count > 1)
            {
                var pre2 = new MepBatchFailurePreprocessor();
                using (Transaction t2 = StartMepBatch(doc, "MEP 彎頭連接", pre2))
                {
                    var conns = new List<Connector>();
                    foreach (var (_, c) in alive)
                        foreach (Connector cn in c.ConnectorManager.Connectors)
                            if (cn.ConnectorType == ConnectorType.End && !cn.IsConnected) conns.Add(cn);
                    // 以格點分桶找重合端點
                    double cell = Math.Max(tol * 4, 0.05);
                    var buckets = new Dictionary<(long, long, long), List<Connector>>();
                    (long, long, long) Key(XYZ p) => ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell), (long)Math.Floor(p.Z / cell));
                    foreach (var cn in conns) { var k = Key(cn.Origin); if (!buckets.TryGetValue(k, out var l)) buckets[k] = l = new List<Connector>(); l.Add(cn); }
                    var used = new HashSet<Connector>();
                    foreach (var a in conns)
                    {
                        if (used.Contains(a)) continue;
                        var k = Key(a.Origin);
                        var cand = new List<Connector>();
                        for (long dx = -1; dx <= 1; dx++) for (long dy = -1; dy <= 1; dy++) for (long dz = -1; dz <= 1; dz++)
                                    if (buckets.TryGetValue((k.Item1 + dx, k.Item2 + dy, k.Item3 + dz), out var l))
                                        cand.AddRange(l.Where(b => b != a && !used.Contains(b) && b.Owner.Id != a.Owner.Id && b.Origin.DistanceTo(a.Origin) <= tol));
                        if (cand.Count != 1) continue;
                        var b0 = cand[0];
                        var da = ((a.Owner as MEPCurve)?.Location as LocationCurve)?.Curve as Line;
                        var db = ((b0.Owner as MEPCurve)?.Location as LocationCurve)?.Curve as Line;
                        if (da == null || db == null) continue;
                        if (Math.Abs(da.Direction.DotProduct(db.Direction)) > 0.999) continue; // 平行：不加彎頭
                        try
                        {
                            using (var st = new SubTransaction(doc))
                            {
                                st.Start();
                                doc.Create.NewElbowFitting(a, b0);
                                st.Commit();
                            }
                            used.Add(a); used.Add(b0); elbows++;
                        }
                        catch { elbowFail++; }
                    }
                    t2.Commit();
                }
            }

            var deleted = pre.DeletedIds;
            return new
            {
                DryRun = dryRun,
                Requested = arr.Count,
                Created = dryRun ? created.Count : alive.Count,
                SkippedShort = skippedShort,
                Failed = errors.Count,
                DeletedByFailureHandling = deleted.Count,
                Warnings = pre.Warnings,
                Elbows = elbows,
                ElbowFailures = elbowFail,
                FailureTexts = pre.ErrorTexts,
                Errors = errors.Where(e => e != null).ToList(),
                Ids = returnIds && !dryRun ? alive.Select(x => new { Index = x.idx, Id = x.c.Id.GetIdValue() }).ToList() : null
            };
        }

        /// <summary>
        /// create_box_elements：以 DirectShape 建立矩形方塊（設備/電盤 LOD200 外框）。
        /// items[{ category（MechanicalEquipment/ElectricalEquipment/GenericModel…）, name, center:[x,y]（mm）, baseZ（絕對高程 mm）,
        ///         size:[L,W,H]（mm，L 沿旋轉後 X）, rotationDeg, mark, comments, params{} }]
        /// </summary>
        private object CreateBoxElements(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var arr = parameters["items"] as JArray ?? throw new Exception("請提供 items");
            var defaults = parameters["defaults"] as JObject;
            var pre = new MepBatchFailurePreprocessor();
            var results = new List<object>(); int ok = 0;
            using (Transaction t = StartMepBatch(doc, "建立設備方塊（DirectShape）", pre))
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    try
                    {
                        var it = MergeDefaults(defaults, arr[i]);
                        string catName = it["category"]?.Value<string>() ?? "MechanicalEquipment";
                        BuiltInCategory bic;
                        if (!Enum.TryParse("OST_" + catName.Replace(" ", ""), out bic) && !Enum.TryParse(catName, out bic))
                            throw new Exception("不支援的品類: " + catName);
                        var c = it["center"] as JArray ?? throw new Exception("請提供 center");
                        double cx = c[0].Value<double>() / 304.8, cy = c[1].Value<double>() / 304.8;
                        double bz = (it["baseZ"]?.Value<double>() ?? 0) / 304.8;
                        var s = it["size"] as JArray ?? throw new Exception("請提供 size [L,W,H]");
                        double L = s[0].Value<double>() / 304.8, W = s[1].Value<double>() / 304.8, H = s[2].Value<double>() / 304.8;
                        if (L <= 0 || W <= 0 || H <= 0) throw new Exception("size 必須為正值");
                        double rot = (it["rotationDeg"]?.Value<double>() ?? 0) * Math.PI / 180.0;
                        XYZ ux = new XYZ(Math.Cos(rot), Math.Sin(rot), 0), uy = new XYZ(-Math.Sin(rot), Math.Cos(rot), 0);
                        XYZ o = new XYZ(cx, cy, bz);
                        var pts = new[] { o - ux * (L / 2) - uy * (W / 2), o + ux * (L / 2) - uy * (W / 2), o + ux * (L / 2) + uy * (W / 2), o - ux * (L / 2) + uy * (W / 2) };
                        var loop = new CurveLoop();
                        for (int k = 0; k < 4; k++) loop.Append(Line.CreateBound(pts[k], pts[(k + 1) % 4]));
                        Solid solid = GeometryCreationUtilities.CreateExtrusionGeometry(new[] { loop }, XYZ.BasisZ, H);
                        var ds = DirectShape.CreateElement(doc, new ElementId(bic));
                        ds.ApplicationId = "RevitMCP"; ds.ApplicationDataId = it["mark"]?.ToString() ?? Guid.NewGuid().ToString();
                        ds.SetShape(new GeometryObject[] { solid });
                        string nm = it["name"]?.Value<string>();
                        if (!string.IsNullOrEmpty(nm)) { try { ds.SetName(nm); } catch { try { ds.Name = nm; } catch { } } }
                        ApplyCommonParams(ds, it);
                        ok++;
                        results.Add(new { Index = i, Id = ds.Id.GetIdValue() });
                    }
                    catch (Exception ex) { results.Add(new { Index = i, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { Requested = arr.Count, Created = ok, Warnings = pre.Warnings, DeletedByFailureHandling = pre.DeletedIds.Count, FailureTexts = pre.ErrorTexts, Results = results };
        }

        #endregion
    }
}
