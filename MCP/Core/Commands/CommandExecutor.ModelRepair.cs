using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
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
        #region 模型修補：整組成敗、錯誤自動回滾、門窗消失保護、帷幕豎框

        /// <summary>警告保留（不刪除，警告數維持真實）；任何錯誤記錄後回滾，不跳對話框。</summary>
        private class RollbackOnError : IFailuresPreprocessor
        {
            public readonly List<string> Errors = new List<string>();
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                bool err = false;
                foreach (var f in a.GetFailureMessages())
                    if (f.GetSeverity() != FailureSeverity.Warning) { err = true; Errors.Add(f.GetDescriptionText()); }
                return err ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        private static ElementId RepairId(JToken t) => new ElementId((IdType)t.Value<long>());

        private static Dictionary<long, string> RepairGuardSet(Document doc)
        {
            var d = new Dictionary<long, string>();
            foreach (var c in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Planting, BuiltInCategory.OST_Parking, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_StairsRailing, BuiltInCategory.OST_Stairs })
                foreach (Element e in new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType())
                    d[(long)e.Id.GetIdValue()] = c + "|" + e.Name;
            return d;
        }

        private object RepairBatch(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            var groups = parameters["groups"] as JArray ?? throw new Exception("請提供 groups");
            var results = new List<object>();
            int ok = 0;
            foreach (JToken g in groups)
            {
                string name = g["name"]?.Value<string>() ?? "";
                var log = new List<object>();
                var keys = new Dictionary<string, ElementId>();
                var allowed = new HashSet<long>();
                string fail = null;
                var before = RepairGuardSet(doc);
                int warnBefore = doc.GetWarnings().Count;
                using (var tg = new TransactionGroup(doc, "模型修補 " + name))
                {
                    tg.Start();
                    try
                    {
                        foreach (JToken op in (JArray)g["ops"])
                        {
                            // 樓梯編輯範圍（StairsEditScope）不能在已開啟的交易內啟動，自行管理交易
                            if (op["op"]?.Value<string>() == "create_stairs") { log.Add(RepairCreateStairs(doc, op, keys)); continue; }
                            var fp = new RollbackOnError();
                            using (var t = new Transaction(doc, "修補 " + op["op"]))
                            {
                                t.Start();
                                var o = t.GetFailureHandlingOptions();
                                o.SetFailuresPreprocessor(fp);
                                o.SetForcedModalHandling(false);
                                o.SetClearAfterRollback(true);
                                t.SetFailureHandlingOptions(o);
                                object r = RepairOp(doc, op, keys, allowed);
                                doc.Regenerate();
                                if (t.Commit() != TransactionStatus.Committed) throw new Exception(op["op"] + ": " + string.Join(" / ", fp.Errors));
                                log.Add(r);
                            }
                        }
                        var after = RepairGuardSet(doc);
                        var lost = before.Keys.Where(k => !after.ContainsKey(k) && !allowed.Contains(k)).ToList();
                        if (lost.Count > 0) throw new Exception("未列入刪除清單的元件消失，已回滾: " + string.Join(", ", lost.Take(10).Select(k => k + "(" + before[k] + ")")));
                        foreach (JToken op in (JArray)g["ops"])
                            if (op["verify"] != null) RepairVerify(doc, op, keys);
                    }
                    catch (Exception ex) { fail = ex.Message; }
                    int warnAfter = fail == null ? doc.GetWarnings().Count : warnBefore;
                    if (fail != null || dryRun) tg.RollBack(); else { tg.Assimilate(); ok++; }
                    results.Add(new { name, success = fail == null, error = fail, warnDelta = warnAfter - warnBefore, log });
                }
            }
            return new { dryRun, groups = groups.Count, applied = ok, failed = results.Count(x => !(bool)x.GetType().GetProperty("success").GetValue(x)), warnings = doc.GetWarnings().Count, results };
        }

        private ElementId RepairRef(JToken t, Dictionary<string, ElementId> keys)
        {
            if (t.Type == JTokenType.String && t.Value<string>().StartsWith("$")) return keys[t.Value<string>().Substring(1)];
            return RepairId(t);
        }

        private void RepairVerify(Document doc, JToken op, Dictionary<string, ElementId> keys)
        {
            var e = doc.GetElement(op["key"] != null ? keys[op["key"].Value<string>()] : RepairRef(op["id"], keys));
            var p = (e?.Location as LocationPoint)?.Point ?? throw new Exception("驗證失敗：元件沒有位置點");
            var v = op["verify"];
            double d = Math.Sqrt(Math.Pow(p.X * 304.8 - v[0].Value<double>(), 2) + Math.Pow(p.Y * 304.8 - v[1].Value<double>(), 2));
            if (d > 15) throw new Exception($"驗證失敗：位置差 {d:F0} mm");
        }

        private object RepairOp(Document doc, JToken op, Dictionary<string, ElementId> keys, HashSet<long> allowed)
        {
            string kind = op["op"].Value<string>();
            Action<Element> remember = e => { if (op["key"] != null) keys[op["key"].Value<string>()] = e.Id; };
            switch (kind)
            {
                case "set_wall_curve":
                {
                    var w = doc.GetElement(RepairRef(op["id"], keys)) as Wall ?? throw new Exception("不是牆");
                    var lc = (LocationCurve)w.Location;
                    double z = lc.Curve.GetEndPoint(0).Z;
                    XYZ a = Mm(op["start"]), b = Mm(op["end"]);
                    if (op["disallowJoin"]?.Value<bool>() == true) { WallUtils.DisallowWallJoinAtEnd(w, 0); WallUtils.DisallowWallJoinAtEnd(w, 1); }
                    lc.Curve = Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z));
                    return new { kind, id = w.Id.GetIdValue() };
                }
                case "create_wall":
                {
                    var wt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Name == op["type"].Value<string>()) ?? throw new Exception("找不到牆類型 " + op["type"]);
                    var lv = FindLevelExact(doc, op["level"].Value<string>()) ?? throw new Exception("找不到樓層");
                    XYZ a = Mm(op["start"]), b = Mm(op["end"]);
                    var w = Wall.Create(doc, Line.CreateBound(new XYZ(a.X, a.Y, lv.Elevation), new XYZ(b.X, b.Y, lv.Elevation)), wt.Id, lv.Id, op["height"].Value<double>() / 304.8, (op["baseOffset"]?.Value<double>() ?? 0) / 304.8, op["flip"]?.Value<bool>() ?? false, false);
                    if (op["comments"] != null) w.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(op["comments"].Value<string>());
                    remember(w);
                    return new { kind, id = w.Id.GetIdValue() };
                }
                case "place_door":
                {
                    var host = doc.GetElement(RepairRef(op["wallId"], keys)) as Wall ?? throw new Exception("宿主不是牆");
                    var sym = doc.GetElement(RepairId(op["symbolId"])) as FamilySymbol ?? throw new Exception("找不到門類型");
                    if (!sym.IsActive) sym.Activate();
                    var lv = FindLevelExact(doc, op["level"].Value<string>()) ?? throw new Exception("找不到樓層");
                    XYZ p = Mm(op["at"]);
                    var d = doc.Create.NewFamilyInstance(new XYZ(p.X, p.Y, lv.Elevation), sym, host, lv, StructuralType.NonStructural);
                    doc.Regenerate();
                    if (op["facing"] != null && d.CanFlipFacing && d.FacingOrientation.DotProduct(Mm(op["facing"])) < 0) { d.flipFacing(); doc.Regenerate(); }
                    if (op["hand"] != null && d.CanFlipHand && d.HandOrientation.DotProduct(Mm(op["hand"])) < 0) { d.flipHand(); doc.Regenerate(); }
                    if (op["mark"] != null) d.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(op["mark"].Value<string>());
                    if (op["comments"] != null) d.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(op["comments"].Value<string>());
                    remember(d);
                    return new { kind, id = d.Id.GetIdValue() };
                }
                case "move":
                {
                    var id = RepairRef(op["id"], keys);
                    ElementTransformUtils.MoveElement(doc, id, Mm(op["by"]));
                    return new { kind, id = id.GetIdValue() };
                }
                case "change_type":
                {
                    var e = doc.GetElement(RepairRef(op["id"], keys));
                    e.ChangeTypeId(RepairId(op["typeId"]));
                    return new { kind, id = e.Id.GetIdValue() };
                }
                case "flip":
                {
                    var d = doc.GetElement(RepairRef(op["id"], keys)) as FamilyInstance ?? throw new Exception("不是族群實例");
                    if (op["facing"] != null && d.FacingOrientation.DotProduct(Mm(op["facing"])) < 0) d.flipFacing();
                    if (op["hand"] != null && d.HandOrientation.DotProduct(Mm(op["hand"])) < 0) d.flipHand();
                    return new { kind, id = d.Id.GetIdValue() };
                }
                case "set":
                {
                    var e = doc.GetElement(RepairRef(op["id"], keys));
                    var p = e.get_Parameter((BuiltInParameter)Enum.Parse(typeof(BuiltInParameter), op["param"].Value<string>())) ?? throw new Exception("沒有參數 " + op["param"]);
                    bool done = p.StorageType == StorageType.Double ? p.Set(op["value"].Value<double>() / 304.8) : p.StorageType == StorageType.Integer ? p.Set(op["value"].Value<int>()) : p.StorageType == StorageType.ElementId ? p.Set(RepairRef(op["value"], keys)) : p.Set(op["value"].Value<string>());
                    if (!done) throw new Exception("參數寫入失敗 " + op["param"]);
                    return new { kind, id = e.Id.GetIdValue() };
                }
                case "delete":
                {
                    foreach (JToken x in (JArray)op["ids"])
                    {
                        allowed.Add(x.Value<long>());
                        var id = RepairId(x);
                        if (doc.GetElement(id) == null) continue;
                        var gone = doc.Delete(id);
                    }
                    return new { kind, ids = op["ids"] };
                }
                case "join":
                {
                    Element a = doc.GetElement(RepairRef(op["a"], keys)), b = doc.GetElement(RepairRef(op["b"], keys));
                    if (!JoinGeometryUtils.AreElementsJoined(doc, a, b)) JoinGeometryUtils.JoinGeometry(doc, a, b);
                    return new { kind };
                }
                case "unjoin":
                {
                    Element a = doc.GetElement(RepairRef(op["a"], keys)), b = doc.GetElement(RepairRef(op["b"], keys));
                    if (JoinGeometryUtils.AreElementsJoined(doc, a, b)) JoinGeometryUtils.UnjoinGeometry(doc, a, b);
                    return new { kind };
                }
                case "floor_opening":
                {
                    var host = doc.GetElement(RepairRef(op["id"], keys)) as Floor ?? throw new Exception("不是樓板");
                    var ca = new CurveArray(); var p = ((JArray)op["loop"]).Select(Mm).ToList();
                    double z = host.get_BoundingBox(null).Max.Z;
                    for (int i = 0; i < p.Count; i++) { var a = p[i]; var b = p[(i + 1) % p.Count]; ca.Append(Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z))); }
                    var opn = doc.Create.NewOpening(host, ca, false);
                    remember(opn); doc.Regenerate();
                    return new { kind, id = opn.Id.GetIdValue(), hostArea = Math.Round(host.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble() * 0.09290304, 2) };
                }
                case "dup_floor_type":
                {
                    string nm = op["name"].Value<string>();
                    var ft = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault(x => x.Name == nm);
                    if (ft == null)
                    {
                        ft = (FloorType)((FloorType)doc.GetElement(RepairId(op["from"]))).Duplicate(nm);
                        var cs = ft.GetCompoundStructure(); int n = cs.LayerCount, best = 0;
                        for (int i = 1; i < n; i++) if (cs.GetLayerWidth(i) > cs.GetLayerWidth(best)) best = i;
                        double other = Enumerable.Range(0, n).Where(i => i != best).Sum(i => cs.GetLayerWidth(i));
                        cs.SetLayerWidth(best, op["thickness"].Value<double>() / 304.8 - other);
                        if (op["variable"]?.Value<bool>() == true) cs.VariableLayerIndex = best;
                        ft.SetCompoundStructure(cs);
                    }
                    remember(ft);
                    return new { kind, id = ft.Id.GetIdValue(), ft.Name };
                }
                case "create_floor":
                {
                    var lv = FindLevelExact(doc, op["level"].Value<string>()) ?? throw new Exception("找不到樓層");
                    var loops = ((JArray)op["loops"]).Select(l =>
                    {
                        var p = ((JArray)l).Select(Mm).Select(q => new XYZ(q.X, q.Y, lv.Elevation)).ToList(); var cl = new CurveLoop();
                        for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                        return cl;
                    }).ToList();
                    bool st = op["structural"]?.Value<bool>() ?? true; Floor f;
                    if (op["arrow"] != null)
                    {
                        XYZ a = Mm(op["arrow"][0]), b = Mm(op["arrow"][1]);
                        f = Floor.Create(doc, loops, RepairRef(op["typeId"], keys), lv.Id, st, Line.CreateBound(new XYZ(a.X, a.Y, lv.Elevation), new XYZ(b.X, b.Y, lv.Elevation)), op["slope"].Value<double>());
                    }
                    else f = Floor.Create(doc, loops, RepairRef(op["typeId"], keys), lv.Id, st, null, 0.0);
                    f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(op["offset"].Value<double>() / 304.8);
                    if (op["comments"] != null) f.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(op["comments"].Value<string>());
                    remember(f); doc.Regenerate(); var bb = f.get_BoundingBox(null);
                    var zs = HostObjectUtils.GetTopFaces(f).Select(r => f.GetGeometryObjectFromReference(r) as Face).Where(x => x != null).SelectMany(x => x.Triangulate().Vertices).Select(v => v.Z * 304.8).ToList();
                    double tmin = zs.Count > 0 ? zs.Min() : double.NaN, tmax = zs.Count > 0 ? zs.Max() : double.NaN;
                    if (op["expectTop"] != null && (Math.Abs(tmin - op["expectTop"][0].Value<double>()) > 5 || Math.Abs(tmax - op["expectTop"][1].Value<double>()) > 5)) throw new Exception($"頂面高程不符 {tmin:F0}～{tmax:F0}");
                    return new { kind, id = f.Id.GetIdValue(), topMin = Math.Round(tmin), topMax = Math.Round(tmax), bboxMin = Math.Round(bb.Min.Z * 304.8), bboxMax = Math.Round(bb.Max.Z * 304.8), area = Math.Round(f.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble() * 0.09290304, 2) };
                }
                case "dup_wall_type":
                {
                    string nm = op["name"].Value<string>();
                    var wt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Name == nm);
                    if (wt == null)
                    {
                        var src = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Name == op["from"].Value<string>()) ?? throw new Exception("找不到牆類型");
                        wt = (WallType)src.Duplicate(nm); var cs = wt.GetCompoundStructure(); int n = cs.LayerCount, best = 0;
                        for (int i = 1; i < n; i++) if (cs.GetLayerWidth(i) > cs.GetLayerWidth(best)) best = i;
                        double other = Enumerable.Range(0, n).Where(i => i != best).Sum(i => cs.GetLayerWidth(i));
                        cs.SetLayerWidth(best, op["thickness"].Value<double>() / 304.8 - other); wt.SetCompoundStructure(cs);
                    }
                    remember(wt); return new { kind, id = wt.Id.GetIdValue(), wt.Name };
                }
                case "list_railing_types":
                {
                    var l = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().Select(x =>
                    {
                        var bp = x.BalusterPlacement.BalusterPattern; var bs = new List<object>();
                        for (int i = 0; i < bp.GetBalusterCount(); i++) { var b = bp.GetBaluster(i); bs.Add(new { fam = doc.GetElement(b.BalusterFamilyId)?.Name, famId = (long)b.BalusterFamilyId.GetIdValue(), dist = Math.Round(b.DistanceFromPreviousOrSpace * 304.8) }); }
                        return new { id = (long)x.Id.GetIdValue(), x.Name, top = Math.Round(x.TopRailHeight * 304.8), topType = doc.GetElement(x.TopRailType)?.Name, rails = x.RailStructure.GetNonContinuousRailCount(), balusters = bs, posts = new[] { x.BalusterPlacement.PostPattern.StartPost, x.BalusterPlacement.PostPattern.CornerPost, x.BalusterPlacement.PostPattern.EndPost }.Select(b => doc.GetElement(b.BalusterFamilyId)?.Name).ToList() };
                    }).ToList();
                    var syms = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_StairsRailingBaluster).Cast<FamilySymbol>().Select(x => new { id = (long)x.Id.GetIdValue(), n = x.FamilyName + " : " + x.Name }).ToList();
                    var tops = new FilteredElementCollector(doc).OfClass(typeof(TopRailType)).Cast<ElementType>().Select(x => new { id = (long)x.Id.GetIdValue(), n = x.Name }).ToList();
                    return new { kind, types = l, balusters = syms, topRails = tops };
                }
                case "list_stairs_types":
                {
                    var l = new FilteredElementCollector(doc).OfClass(typeof(StairsType)).Cast<StairsType>().Select(x => new
                    {
                        id = (long)x.Id.GetIdValue(), x.Name,
                        maxRiser = Math.Round(x.MaxRiserHeight * 304.8, 1), minTread = Math.Round(x.MinTreadDepth * 304.8, 1), minWidth = Math.Round(x.MinRunWidth * 304.8, 1),
                        runType = doc.GetElement(x.RunType)?.Name, landingType = doc.GetElement(x.LandingType)?.Name
                    }).ToList();
                    return new { kind, types = l };
                }
                case "dup_railing_type":
                {
                    string nm = op["name"].Value<string>();
                    var rt = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().FirstOrDefault(x => x.Name == nm);
                    if (rt == null) rt = (RailingType)((RailingType)doc.GetElement(RepairId(op["from"]))).Duplicate(nm);
                    if (op["height"] != null) rt.TopRailHeight = op["height"].Value<double>() / 304.8;
                    if (op["topRailType"] != null) rt.TopRailType = RepairId(op["topRailType"]);
                    if (op["removeRails"]?.Value<bool>() == true) { var rs = rt.RailStructure; while (rs.GetNonContinuousRailCount() > 0) rs.RemoveNonContinuousRail(0); }
                    var bp = rt.BalusterPlacement.BalusterPattern;
                    if (op["balusterFamily"] != null) for (int i = 0; i < bp.GetBalusterCount(); i++) bp.GetBaluster(i).BalusterFamilyId = RepairId(op["balusterFamily"]);
                    if (op["spacing"] != null && bp.GetBalusterCount() > 0)
                    {
                        while (bp.GetBalusterCount() > 1) bp.RemoveBaluster(bp.GetBalusterCount() - 1);
                        bp.GetBaluster(0).DistanceFromPreviousOrSpace = op["spacing"].Value<double>() / 304.8; bp.PatternAngle = 0;
                    }
                    if (op["postFamily"] != null) { var pp = rt.BalusterPlacement.PostPattern; foreach (var b in new[] { pp.StartPost, pp.CornerPost, pp.EndPost }) b.BalusterFamilyId = RepairId(op["postFamily"]); }
                    remember(rt); return new { kind, id = rt.Id.GetIdValue(), rt.Name, top = Math.Round(rt.TopRailHeight * 304.8), n = bp.GetBalusterCount(), d = bp.GetBalusterCount() > 0 ? Math.Round(bp.GetBaluster(0).DistanceFromPreviousOrSpace * 304.8) : 0 };
                }
                case "railing_rails":
                {
                    var rt = doc.GetElement(RepairRef(op["id"], keys)) as RailingType ?? throw new Exception("不是欄杆類型"); var rs = rt.RailStructure;
                    while (rs.GetNonContinuousRailCount() > 0) rs.RemoveNonContinuousRail(0);
                    int n = 0; foreach (JToken h in (JArray)op["heights"]) { rs.AddNonContinuousRail("橫桿" + (++n), h.Value<double>() / 304.8, 0.0); }
                    for (int i = 0; i < rs.GetNonContinuousRailCount(); i++) rs.GetNonContinuousRail(i).ProfileId = RepairRef(op["profileId"], keys);
                    return new { kind, id = rt.Id.GetIdValue(), rails = rs.GetNonContinuousRailCount() };
                }
                case "set_layer_material":
                {
                    var ht = doc.GetElement(RepairRef(op["id"], keys)) as HostObjAttributes ?? throw new Exception("不是構造類型"); var cs = ht.GetCompoundStructure() ?? throw new Exception("沒有構造層");
                    string mn = op["material"].Value<string>(); var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name == mn) ?? throw new Exception("找不到材質 " + mn);
                    int best = 0; for (int i = 1; i < cs.LayerCount; i++) if (cs.GetLayerWidth(i) > cs.GetLayerWidth(best)) best = i;
                    cs.SetMaterialId(best, mat.Id); ht.SetCompoundStructure(cs); return new { kind, id = ht.Id.GetIdValue(), material = mat.Name };
                }
                case "where":
                {
                    var l = new List<object>(); Func<double, double> mm = v => Math.Round(v * 304.8);
                    foreach (JToken x in (JArray)op["ids"])
                    {
                        var e = doc.GetElement(RepairId(x)); if (e == null) continue; var bb = e.get_BoundingBox(null); var lp = (e.Location as LocationPoint)?.Point; var fi = e as FamilyInstance;
                        l.Add(new { id = (long)e.Id.GetIdValue(), e.Name, fam = fi?.Symbol?.FamilyName, p = lp == null ? null : new[] { mm(lp.X), mm(lp.Y), mm(lp.Z) }, face = fi == null ? null : new[] { Math.Round(fi.FacingOrientation.X, 2), Math.Round(fi.FacingOrientation.Y, 2) }, host = fi?.Host == null ? 0L : (long)fi.Host.Id.GetIdValue(), min = bb == null ? null : new[] { mm(bb.Min.X), mm(bb.Min.Y), mm(bb.Min.Z) }, max = bb == null ? null : new[] { mm(bb.Max.X), mm(bb.Max.Y), mm(bb.Max.Z) } });
                    }
                    return new { kind, l };
                }
                case "railing_info":
                {
                    // 唯讀：欄杆宿主、是否為系統預設路徑、路徑各段端點（mm，含 z）與外框
                    var l = new List<object>(); Func<double, double> mm = v => Math.Round(v * 304.8);
                    foreach (JToken x in (JArray)op["ids"])
                    {
                        var r = doc.GetElement(RepairId(x)) as Railing; if (r == null) continue; var bb = r.get_BoundingBox(null);
                        var path = r.GetPath().Select(c => new[] { new[] { mm(c.GetEndPoint(0).X), mm(c.GetEndPoint(0).Y), mm(c.GetEndPoint(0).Z) }, new[] { mm(c.GetEndPoint(1).X), mm(c.GetEndPoint(1).Y), mm(c.GetEndPoint(1).Z) } }).ToList();
                        l.Add(new { id = (long)r.Id.GetIdValue(), host = r.HasHost ? (long)r.HostId.GetIdValue() : 0L, isDefault = r.HasHost && r.IsDefault, canReset = r.HasHost && r.CanReset, flipped = r.Flipped, type = doc.GetElement(r.GetTypeId())?.Name, path, min = bb == null ? null : new[] { mm(bb.Min.X), mm(bb.Min.Y), mm(bb.Min.Z) }, max = bb == null ? null : new[] { mm(bb.Max.X), mm(bb.Max.Y), mm(bb.Max.Z) } });
                    }
                    return new { kind, l };
                }
                case "reset_railing":
                {
                    // 樓梯／坡道上的欄杆重設回系統依宿主產生的預設路徑
                    var r = doc.GetElement(RepairRef(op["id"], keys)) as Railing ?? throw new Exception("不是欄杆");
                    if (!r.HasHost || !r.CanReset) throw new Exception("欄杆沒有宿主或不能重設（CanReset=false）");
                    Func<double, double> mm = v => Math.Round(v * 304.8);
                    var b0 = r.get_BoundingBox(null); bool def0 = r.IsDefault;
                    r.Reset(); doc.Regenerate();
                    var b1 = r.get_BoundingBox(null);
                    return new { kind, id = (long)r.Id.GetIdValue(), host = (long)r.HostId.GetIdValue(), wasDefault = def0, isDefault = r.IsDefault, before = new[] { mm(b0.Min.Z), mm(b0.Max.Z) }, after = new[] { mm(b1.Min.Z), mm(b1.Max.Z) }, minXY = new[] { mm(b1.Min.X), mm(b1.Min.Y) }, maxXY = new[] { mm(b1.Max.X), mm(b1.Max.Y) } };
                }
                case "create_railing":
                {
                    var lv = FindLevelExact(doc, op["level"].Value<string>()) ?? throw new Exception("找不到樓層");
                    var p = ((JArray)op["path"]).Select(Mm).Select(q => new XYZ(q.X, q.Y, lv.Elevation)).ToList(); var cl = new CurveLoop();
                    for (int i = 0; i < p.Count - 1; i++) cl.Append(Line.CreateBound(p[i], p[i + 1]));
                    var r = Railing.Create(doc, cl, RepairRef(op["typeId"], keys), lv.Id);
                    r.get_Parameter(BuiltInParameter.STAIRS_RAILING_HEIGHT_OFFSET)?.Set(op["offset"].Value<double>() / 304.8);
                    if (op["comments"] != null) r.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(op["comments"].Value<string>());
                    remember(r); doc.Regenerate(); var bb = r.get_BoundingBox(null);
                    return new { kind, id = r.Id.GetIdValue(), zMin = Math.Round(bb.Min.Z * 304.8), zMax = Math.Round(bb.Max.Z * 304.8), len = Math.Round(r.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH)?.AsDouble() * 304.8 ?? 0) };
                }
                case "create_wall_profile":
                {
                    var wt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(x => x.Name == op["type"].Value<string>()) ?? throw new Exception("找不到牆類型 " + op["type"]);
                    var lv = FindLevelExact(doc, op["level"].Value<string>()) ?? throw new Exception("找不到樓層");
                    var p = ((JArray)op["profile"]).Select(q => new XYZ(q[0].Value<double>() / 304.8, q[1].Value<double>() / 304.8, q[2].Value<double>() / 304.8)).ToList();
                    var cv = new List<Curve>(); for (int i = 0; i < p.Count; i++) cv.Add(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                    var w = Wall.Create(doc, cv, wt.Id, lv.Id, op["structural"]?.Value<bool>() ?? true);
                    if (op["comments"] != null) w.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(op["comments"].Value<string>());
                    WallUtils.DisallowWallJoinAtEnd(w, 0); WallUtils.DisallowWallJoinAtEnd(w, 1);
                    remember(w); doc.Regenerate(); var bb = w.get_BoundingBox(null);
                    return new { kind, id = w.Id.GetIdValue(), zMin = Math.Round(bb.Min.Z * 304.8), zMax = Math.Round(bb.Max.Z * 304.8), vol = Math.Round((w.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED)?.AsDouble() ?? 0) * 0.0283168, 3) };
                }
                default: throw new Exception("未知操作 " + kind);
            }
        }

        /// <summary>地形控制點與頂面三角網（mm）。</summary>
        private object GetToposolidMesh(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var t = doc.GetElement(RepairId(parameters["id"])) as Toposolid ?? throw new Exception("不是 Toposolid");
            Func<double, double> mm = v => Math.Round(v * 304.8, 1);
            var vs = t.GetSlabShapeEditor().SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => new[] { mm(v.Position.X), mm(v.Position.Y), mm(v.Position.Z) }).ToList();
            var tri = new List<double[]>();
            foreach (var so in t.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }).OfType<Solid>().Where(x => x.Faces.Size > 0))
                foreach (Face f in so.Faces)
                {
                    Mesh m = f.Triangulate(1.0); if (m == null) continue;
                    for (int i = 0; i < m.NumTriangles; i++)
                    {
                        var k = m.get_Triangle(i); XYZ a = k.get_Vertex(0), b = k.get_Vertex(1), c = k.get_Vertex(2);
                        XYZ n = (b - a).CrossProduct(c - a); if (n.GetLength() < 1e-9 || n.Normalize().Z < 0.02) continue;
                        tri.Add(new[] { mm(a.X), mm(a.Y), mm(a.Z), mm(b.X), mm(b.Y), mm(b.Z), mm(c.X), mm(c.Y), mm(c.Z) });
                    }
                }
            return new { vertices = vs, triangles = tri };
        }

        /// <summary>地形控制點重整坡：set＝既有點新高程、add＝新增點（絕對高程 mm）。整組成敗，元件消失即回滾，完成後逐點驗證。</summary>
        private object RegradeToposolid(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document; bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            var tp = doc.GetElement(RepairId(parameters["id"])) as Toposolid ?? throw new Exception("不是 Toposolid");
            Func<JToken, List<XYZ>> rd = a => ((JArray)a ?? new JArray()).Select(q => new XYZ(q[0].Value<double>() / 304.8, q[1].Value<double>() / 304.8, q[2].Value<double>() / 304.8)).ToList();
            var set = rd(parameters["set"]); var add = rd(parameters["add"]); var fp = new RollbackOnError(); var before = RepairGuardSet(doc); int w0 = doc.GetWarnings().Count;
            string fail = null; int nset = 0, rejected = 0, off = 0; double maxErr = 0, plane = double.NaN, spread = 0; var bad = new List<double[]>(); int nv = 0;
            var grid = new Dictionary<long, XYZ>(); Func<double, double, long> key = (x, y) => (long)Math.Round(x * 304.8 / 10.0) * 100000000L + (long)Math.Round(y * 304.8 / 10.0);
            foreach (var p in set.Concat(add)) grid[key(p.X, p.Y)] = p;
            Func<XYZ, XYZ> near = v => { XYZ b = null; double bd = 0.05; for (int i = -1; i <= 1; i++) for (int j = -1; j <= 1; j++) { XYZ q; if (grid.TryGetValue(key(v.X + i * 10 / 304.8, v.Y + j * 10 / 304.8), out q)) { double d = Math.Sqrt((q.X - v.X) * (q.X - v.X) + (q.Y - v.Y) * (q.Y - v.Y)); if (d < bd) { bd = d; b = q; } } } return b; };
            using (var tg = new TransactionGroup(doc, "地形重整坡"))
            {
                tg.Start();
                try
                {
                    Action<Transaction> q2 = t => { var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(fp); o.SetForcedModalHandling(false); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o); };
                    var ed = tp.GetSlabShapeEditor();
                    using (var t = new Transaction(doc, "加點")) { t.Start(); q2(t); if (!ed.IsEnabled) ed.Enable(); if (add.Count > 0) { try { ed.AddPoints(add); } catch { foreach (var p in add) { try { ed.AddPoints(new List<XYZ> { p }); } catch { rejected++; } } } } doc.Regenerate(); if (t.Commit() != TransactionStatus.Committed) throw new Exception("加點失敗 " + string.Join(" / ", fp.Errors)); }
                    using (var t = new Transaction(doc, "設高程"))
                    {
                        t.Start(); q2(t); ed = tp.GetSlabShapeEditor();
                        var all = ed.SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => new { v, p = near(v.Position), pos = v.Position }).Where(x => x.p != null && Math.Abs(x.p.Z - x.pos.Z) > 0.5 / 304.8).ToList();
                        if (all.Count > 0)
                        {
                            var probe = all.Where((x, i) => i % Math.Max(1, all.Count / 5) == 0).Take(5).Select(x => x.pos).ToList();
                            foreach (var x in all.Where(x => probe.Contains(x.pos)).ToList()) ed.ModifySubElement(x.v, 0.0);
                            doc.Regenerate(); ed = tp.GetSlabShapeEditor();
                            var zs = ed.SlabShapeVertices.Cast<SlabShapeVertex>().Where(v => probe.Any(p => Math.Abs(p.X - v.Position.X) < 0.01 && Math.Abs(p.Y - v.Position.Y) < 0.01)).Select(v => v.Position.Z).ToList();
                            plane = zs.Average(); spread = (zs.Max() - zs.Min()) * 304.8; if (spread > 1) throw new Exception("基準面不一致 " + spread);
                            foreach (var v in ed.SlabShapeVertices.Cast<SlabShapeVertex>().ToList()) { var p = near(v.Position); if (p == null || Math.Abs(p.Z - v.Position.Z) < 0.5 / 304.8) continue; ed.ModifySubElement(v, p.Z - plane); nset++; }
                            doc.Regenerate();
                        }
                        if (t.Commit() != TransactionStatus.Committed) throw new Exception("設高程失敗 " + string.Join(" / ", fp.Errors));
                    }
                    foreach (SlabShapeVertex v in tp.GetSlabShapeEditor().SlabShapeVertices) { nv++; var p = near(v.Position); if (p == null) continue; double e = Math.Abs(p.Z - v.Position.Z) * 304.8; maxErr = Math.Max(maxErr, e); if (e > 3) { off++; if (bad.Count < 5) bad.Add(new[] { p.X * 304.8, p.Y * 304.8, p.Z * 304.8, v.Position.Z * 304.8 }); } }
                    var after = RepairGuardSet(doc); var lost = before.Keys.Where(k => !after.ContainsKey(k)).ToList(); if (lost.Count > 0) throw new Exception("元件消失: " + string.Join(",", lost.Take(8)));
                }
                catch (Exception ex) { fail = ex.Message; }
                int w1 = fail == null ? doc.GetWarnings().Count : w0;
                if (fail != null || dryRun) tg.RollBack(); else tg.Assimilate();
                return new { dryRun, success = fail == null, error = fail, requestedSet = set.Count, requestedAdd = add.Count, rejected, modified = nset, vertices = nv, planeMm = Math.Round(plane * 304.8, 1), offCount = off, maxErrMm = Math.Round(maxErr, 1), bad, warnDelta = w1 - w0 };
            }
        }

        /// <summary>完整警告配對（不截斷）。</summary>
        private object GetWarningsFull(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string c = parameters["contains"]?.Value<string>();
            var rows = new List<object>();
            foreach (var w in doc.GetWarnings())
            {
                string tx = w.GetDescriptionText();
                if (c != null && tx.IndexOf(c, StringComparison.OrdinalIgnoreCase) < 0) continue;
                rows.Add(new { m = tx, ids = w.GetFailingElements().Concat(w.GetAdditionalElements()).Select(i => (long)i.GetIdValue()).Distinct().ToList() });
            }
            return new { count = rows.Count, rows };
        }

        /// <summary>牆完整資料：定位線、樓層、底頂高程、實際外框、翻面、內嵌與附掛元件。</summary>
        private object GetWallsFull(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var ids = (parameters["elementIds"] as JArray)?.Select(t => RepairId(t)).ToList();
            IEnumerable<Wall> walls = ids != null ? ids.Select(i => doc.GetElement(i)).OfType<Wall>() : new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>();
            var list = new List<object>();
            foreach (var w in walls)
            {
                var c = (w.Location as LocationCurve)?.Curve;
                var bb = w.get_BoundingBox(null);
                Func<double, double> mm = v => Math.Round(v * 304.8, 1);
                list.Add(new
                {
                    id = (long)w.Id.GetIdValue(), type = w.WallType.Name, kind = w.WallType.Kind.ToString(), th = mm(w.Width),
                    lv = doc.GetElement(w.LevelId)?.Name, line = c is Line,
                    p = c == null ? null : new[] { mm(c.GetEndPoint(0).X), mm(c.GetEndPoint(0).Y), mm(c.GetEndPoint(1).X), mm(c.GetEndPoint(1).Y) },
                    z = bb == null ? null : new[] { mm(bb.Min.Z), mm(bb.Max.Z) },
                    bo = mm(w.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0), h = mm(w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0),
                    top = (w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.AsElementId() is ElementId te && te != ElementId.InvalidElementId) ? doc.GetElement(te)?.Name : null,
                    loc = w.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger(), flip = w.Flipped, o = new[] { Math.Round(w.Orientation.X, 3), Math.Round(w.Orientation.Y, 3) },
                    ins = w.WallType.Kind == WallKind.Curtain ? null : w.FindInserts(true, true, true, true).Select(i => (long)i.GetIdValue()).ToList(),
                    cm = w.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString()
                });
            }
            return new { count = list.Count, walls = list };
        }

        /// <summary>帷幕豎框：action = list | import（sourcePath，從樣板或專案複製豎框類型）| duplicate（items:[{fromId,newName,params:{BIP:mm}}]）| set_wall_types（items:[{wallTypeId,params:{BIP:豎框類型Id或null}}]）| count | dump（wallTypeId 參數）| add_on_grids（wallIds,typeId）。</summary>
        private object CurtainMullions(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string act = parameters["action"]?.Value<string>() ?? "list";
            Func<Document, List<MullionType>> all = d => new FilteredElementCollector(d).OfClass(typeof(MullionType)).Cast<MullionType>().ToList();
            Func<MullionType, object> row = m => new
            {
                id = (long)m.Id.GetIdValue(), family = m.FamilyName, name = m.Name,
                p = m.Parameters.Cast<Parameter>().Where(x => x.StorageType == StorageType.Double).GroupBy(x => x.Definition.Name).ToDictionary(x => x.Key + "|" + ((InternalDefinition)x.First().Definition).BuiltInParameter, x => Math.Round(x.First().AsDouble() * 304.8, 1))
            };
            if (act == "list") return new { types = all(doc).Select(row).ToList() };
            if (act == "count")
                return new { mullions = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).OfCategory(BuiltInCategory.OST_CurtainWallMullions).GroupBy(e => e.Name).ToDictionary(x => x.Key, x => x.Count()) };
            if (act == "dump")
            {
                var e = doc.GetElement(RepairId(parameters["wallTypeId"]));
                return new { name = e.Name, p = e.Parameters.Cast<Parameter>().Select(x => new { n = x.Definition.Name, bip = ((InternalDefinition)x.Definition).BuiltInParameter.ToString(), v = x.StorageType == StorageType.ElementId ? x.AsElementId().GetIdValue().ToString() : x.AsValueString() ?? x.AsString(), ro = x.IsReadOnly }).OrderBy(x => x.n).ToList() };
            }
            var fp = new RollbackOnError();
            Action<Transaction> quiet = t => { var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(fp); o.SetForcedModalHandling(false); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o); };
            if (act == "import")
            {
                string path = parameters["sourcePath"].Value<string>();
                bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
                // 來源若已開啟，OpenDocumentFile 會傳回同一份文件；直接沿用且不關閉，以免丟掉使用者未存檔的修改。
                string full = System.IO.Path.GetFullPath(path);
                Document opened = _uiApp.Application.Documents.Cast<Document>().FirstOrDefault(d => string.Equals(d.PathName, full, StringComparison.OrdinalIgnoreCase));
                if (opened != null && opened.Equals(doc)) throw new Exception("來源檔就是目前的文件，不需要匯入");
                Document src = opened ?? _uiApp.Application.OpenDocumentFile(full);
                List<object> added;
                List<string> skipped;
                try
                {
                    var srcTypes = all(src);
                    if (srcTypes.Count == 0) return new { dryRun, imported = 0, note = "來源沒有豎框類型" };
                    // Revit 直接複製類型時，遇到同名不會套用 UseDestinationTypes，而是把複製進來的類型改名（加「 2」），所以先排除目前文件已有的同名類型。
                    Func<MullionType, string> key = m => m.FamilyName + ":" + m.Name;
                    var existing = new HashSet<string>(all(doc).Select(key), StringComparer.OrdinalIgnoreCase);
                    skipped = srcTypes.Where(m => existing.Contains(key(m))).Select(key).ToList();
                    var ids = srcTypes.Where(m => !existing.Contains(key(m))).Select(m => m.Id).ToList();
                    if (ids.Count == 0) return new { dryRun, imported = 0, added = new List<object>(), skipped, note = "來源的豎框類型目前文件都已有同名類型", types = all(doc).Select(row).ToList() };
                    using (var t = new Transaction(doc, "匯入豎框類型"))
                    {
                        t.Start(); quiet(t);
                        var before = new HashSet<ElementId>(all(doc).Select(m => m.Id));
                        var opt = new CopyPasteOptions(); opt.SetDuplicateTypeNamesHandler(new RepairUseDestination());
                        ElementTransformUtils.CopyElements(src, ids, doc, Transform.Identity, opt);
                        doc.Regenerate();
                        added = all(doc).Where(m => !before.Contains(m.Id)).Select(row).ToList();
                        if (dryRun) t.RollBack();
                        else if (t.Commit() != TransactionStatus.Committed) throw new Exception(string.Join(" / ", fp.Errors));
                    }
                }
                finally { if (opened == null) src.Close(false); }
                return new { dryRun, imported = added.Count, added, skipped, types = all(doc).Select(row).ToList() };
            }
            using (var t = new Transaction(doc, "帷幕豎框 " + act))
            {
                t.Start(); quiet(t);
                var res = new List<object>();
                if (act == "duplicate")
                    foreach (JToken it in (JArray)parameters["items"])
                    {
                        string nn = it["newName"].Value<string>();
                        var m = all(doc).FirstOrDefault(x => x.Name == nn) ?? (MullionType)((MullionType)doc.GetElement(RepairId(it["fromId"]))).Duplicate(nn);
                        if (it["params"] is JObject ps) foreach (var kv in ps) { var p = m.get_Parameter((BuiltInParameter)Enum.Parse(typeof(BuiltInParameter), kv.Key)); if (p == null || !p.Set(kv.Value.Value<double>() / 304.8)) throw new Exception("豎框參數失敗 " + kv.Key); }
                        if (it["materialId"] != null) m.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM)?.Set(RepairId(it["materialId"]));
                        res.Add(row(m));
                    }
                else if (act == "set_wall_types")
                    foreach (JToken it in (JArray)parameters["items"])
                    {
                        var e = doc.GetElement(RepairId(it["wallTypeId"]));
                        foreach (var kv in (JObject)it["params"])
                        {
                            var p = e.get_Parameter((BuiltInParameter)Enum.Parse(typeof(BuiltInParameter), kv.Key)) ?? throw new Exception("沒有參數 " + kv.Key);
                            if (!p.Set(kv.Value.Type == JTokenType.Null ? ElementId.InvalidElementId : RepairId(kv.Value))) throw new Exception("寫入失敗 " + kv.Key);
                        }
                        res.Add(new { id = e.Id.GetIdValue(), e.Name });
                    }
                else if (act == "add_on_grids")
                    foreach (JToken wid in (JArray)parameters["wallIds"])
                    {
                        var w = doc.GetElement(RepairId(wid)) as Wall; var cg = w?.CurtainGrid; if (cg == null) continue;
                        var mt = (MullionType)doc.GetElement(RepairId(parameters["typeId"])); int n = 0;
                        foreach (var gid in cg.GetVGridLineIds().Concat(cg.GetUGridLineIds())) { var gl = (CurtainGridLine)doc.GetElement(gid); var s = gl.AllSegmentCurves; if (s.Size > 0) n += gl.AddMullions(s.get_Item(0), mt, false).Size; }
                        res.Add(new { id = w.Id.GetIdValue(), added = n });
                    }
                else throw new Exception("未知 action " + act);
                doc.Regenerate();
                bool dry = parameters["dryRun"]?.Value<bool>() ?? false;
                int cnt = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).OfCategory(BuiltInCategory.OST_CurtainWallMullions).GetElementCount();
                if (dry) t.RollBack(); else if (t.Commit() != TransactionStatus.Committed) throw new Exception(string.Join(" / ", fp.Errors));
                return new { act, dry, res, mullionCount = cnt, warnings = doc.GetWarnings().Count };
            }
        }

        private class RepairUseDestination : IDuplicateTypeNamesHandler
        {
            public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args) => DuplicateTypeAction.UseDestinationTypes;
        }

        private static Solid RepairPrism(Document doc, Floor f, double z0, double h)
        {
            var sk = doc.GetElement(f.SketchId) as Sketch ?? throw new Exception("樓板沒有草圖 " + f.Id);
            var loops = new List<CurveLoop>();
            foreach (CurveArray ca in sk.Profile)
            {
                var cl = new CurveLoop();
                foreach (Curve c in ca)
                {
                    XYZ a = c.GetEndPoint(0);
                    cl.Append(c.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, z0 - a.Z))));
                }
                loops.Add(cl);
            }
            return GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ.BasisZ, h);
        }

        /// <summary>樓板平面相減：items [{id, cutters:[ids]}]；依草圖輪廓計算，dryRun 只回報重疊面積。有頂點編輯的樓板不處理。</summary>
        private object SubtractFloors(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            double minPiece = (parameters["minPieceM2"]?.Value<double>() ?? 0.05) / 0.09290304;
            var results = new List<object>();
            foreach (JToken it in (JArray)parameters["items"])
            {
                var fp = new RollbackOnError();
                using (var t = new Transaction(doc, "樓板相減"))
                {
                    try
                    {
                        var f = doc.GetElement(RepairId(it["id"])) as Floor ?? throw new Exception("不是樓板");
                        Solid a = RepairPrism(doc, f, 0, 1);
                        double area0 = a.Volume;
                        foreach (JToken c in (JArray)it["cutters"])
                        {
                            var g = doc.GetElement(RepairId(c)) as Floor ?? throw new Exception("切割元件不是樓板 " + c);
                            a = BooleanOperationsUtils.ExecuteBooleanOperation(a, RepairPrism(doc, g, -0.5, 2), BooleanOperationsType.Difference);
                        }
                        var tops = a.Faces.Cast<Face>().OfType<PlanarFace>().Where(x => x.FaceNormal.Z > 0.99 && x.Area > minPiece).ToList();
                        double overlap = area0 - a.Volume;
                        bool shaped = f.GetSlabShapeEditor() != null && f.GetSlabShapeEditor().IsEnabled;
                        var newIds = new List<long>();
                        if (!dryRun)
                        {
                            if (shaped) throw new Exception("樓板有頂點編輯，不自動相減");
                            if (tops.Count == 0) throw new Exception("相減後沒有剩餘面積");
                            t.Start();
                            var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(fp); o.SetForcedModalHandling(false); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o);
                            double off = f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).AsDouble();
                            string cm = f.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(), mk = f.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
                            var created = new List<Floor>();
                            foreach (var tf in tops)
                            {
                                var nf = Floor.Create(doc, tf.GetEdgesAsCurveLoops(), f.GetTypeId(), f.LevelId);
                                nf.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(off);
                                if (cm != null) nf.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(cm);
                                created.Add(nf);
                            }
                            int before = new FilteredElementCollector(doc).WhereElementIsNotElementType().OfClass(typeof(Floor)).GetElementCount();
                            var gone = doc.Delete(f.Id).Select(x => x).ToList();
                            int after = new FilteredElementCollector(doc).WhereElementIsNotElementType().OfClass(typeof(Floor)).GetElementCount();
                            if (before - after != 1) throw new Exception("連帶刪除了其他樓板，已回滾");
                            if (mk != null) created[0].get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mk);
                            if (t.Commit() != TransactionStatus.Committed) throw new Exception(string.Join(" / ", fp.Errors));
                            newIds = created.Select(x => (long)x.Id.GetIdValue()).ToList();
                        }
                        results.Add(new { id = it["id"], ok = true, shaped, areaM2 = Math.Round(area0 * 0.09290304, 3), overlapM2 = Math.Round(overlap * 0.09290304, 3), pieces = tops.Count, newIds });
                    }
                    catch (Exception ex)
                    {
                        if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                        results.Add(new { id = it["id"], ok = false, error = ex.Message });
                    }
                }
            }
            return new { dryRun, results, warnings = doc.GetWarnings().Count };
        }

        /// <summary>樓板草圖輪廓（弧線以弦高 tolMm 細分）、樓層、偏移、類型與形狀頂點。</summary>
        private object GetFloorLoops(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var list = new List<object>();
            Func<double, double> mm = v => Math.Round(v * 304.8, 1);
            foreach (JToken id in (JArray)parameters["floorIds"])
            {
                var f = doc.GetElement(RepairId(id)) as Floor; if (f == null) continue;
                var loops = new List<object>();
                var sk = doc.GetElement(f.SketchId) as Sketch;
                if (sk != null)
                    foreach (CurveArray ca in sk.Profile)
                    {
                        var pts = new List<double[]>();
                        foreach (Curve c in ca)
                        {
                            IList<XYZ> q;
                            if (c is Line) q = new List<XYZ> { c.GetEndPoint(0), c.GetEndPoint(1) };
                            else { int n = Math.Max(4, (int)Math.Ceiling(c.Length * 304.8 / 600.0)); q = Enumerable.Range(0, n + 1).Select(i => c.Evaluate((double)i / n, true)).ToList(); }
                            for (int i = 0; i < q.Count - 1; i++) pts.Add(new[] { mm(q[i].X), mm(q[i].Y) });
                        }
                        loops.Add(pts);
                    }
                var ed = f.GetSlabShapeEditor();
                var vs = ed != null && ed.IsEnabled ? ed.SlabShapeVertices.Cast<SlabShapeVertex>().Select(v => new[] { mm(v.Position.X), mm(v.Position.Y), mm(v.Position.Z) }).ToList() : null;
                list.Add(new { id = (long)f.Id.GetIdValue(), type = f.FloorType.Name, typeId = (long)f.FloorType.Id.GetIdValue(), level = doc.GetElement(f.LevelId)?.Name, offset = mm(f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).AsDouble()), area = Math.Round(f.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble() * 0.09290304, 2), cm = f.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(), mark = f.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString(), loops, vertices = vs });
            }
            return new { floors = list };
        }

        /// <summary>
        /// 建立單一樓板並逐點整坡：items [{name, typeId, levelName, offset, loops:[[[x,y],...]]（可多外框與開口）, boundaryZ:[[x,y,z],...]（邊界頂點絕對高程）, points:[[x,y,z],...]（內部加點）, comments, mark, deleteIds}]。
        /// 每筆整組成敗；刪除舊樓板後比對各品類數量，若有未列入的元件消失即回滾。加點逐點嘗試，被拒絕者回報。
        /// </summary>
        private object BuildGradedFloors(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            var results = new List<object>();
            var cats = new[] { BuiltInCategory.OST_Floors, BuiltInCategory.OST_Planting, BuiltInCategory.OST_Parking, BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Site, BuiltInCategory.OST_PlumbingFixtures };
            Func<HashSet<long>> snap = () => new HashSet<long>(cats.SelectMany(c => new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType().ToElementIds()).Select(i => (long)i.GetIdValue()));
            foreach (JToken it in (JArray)parameters["items"])
            {
                var fp = new RollbackOnError();
                using (var tg = new TransactionGroup(doc, "整坡樓板 " + it["name"]))
                {
                    tg.Start();
                    string fail = null; long newId = 0; int vset = 0, vmiss = 0, added = 0; var rejected = new List<double[]>(); double maxErr = 0; int warn0 = doc.GetWarnings().Count;
                    try
                    {
                        var before = snap();
                        var lv = FindLevelExact(doc, it["levelName"].Value<string>()) ?? throw new Exception("找不到樓層");
                        var loops = ((JArray)it["loops"]).Select(l =>
                        {
                            var p = ((JArray)l).Select(q => new XYZ(q[0].Value<double>() / 304.8, q[1].Value<double>() / 304.8, lv.Elevation)).ToList();
                            var cl = new CurveLoop();
                            for (int i = 0; i < p.Count; i++) cl.Append(Line.CreateBound(p[i], p[(i + 1) % p.Count]));
                            return cl;
                        }).ToList();
                        double off = it["offset"].Value<double>() / 304.8, topZ = lv.Elevation + off;
                        Floor f;
                        Action<Transaction> q2 = t => { var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(fp); o.SetForcedModalHandling(false); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o); };
                        using (var t = new Transaction(doc, "建樓板"))
                        {
                            t.Start(); q2(t);
                            var del = (it["deleteIds"] as JArray)?.Select(x => RepairId(x)).Where(x => doc.GetElement(x) != null).ToList() ?? new List<ElementId>();
                            foreach (var d in del) doc.Delete(d);
                            f = Floor.Create(doc, loops, RepairId(it["typeId"]), lv.Id);
                            f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM).Set(off);
                            if (it["comments"] != null) f.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(it["comments"].Value<string>());
                            if (it["mark"] != null) f.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(it["mark"].Value<string>());
                            if (t.Commit() != TransactionStatus.Committed) throw new Exception("建立失敗: " + string.Join(" / ", fp.Errors));
                            var lost = before.Except(snap()).Except(del.Select(x => (long)x.GetIdValue())).ToList();
                            if (lost.Count > 0) throw new Exception("未列入的元件消失: " + string.Join(",", lost.Take(8)));
                        }
                        newId = (long)f.Id.GetIdValue();
                        var bz = ((JArray)it["boundaryZ"]).Select(q => new XYZ(q[0].Value<double>() / 304.8, q[1].Value<double>() / 304.8, q[2].Value<double>() / 304.8)).ToList();
                        var ip = ((JArray)it["points"]).Select(q => new XYZ(q[0].Value<double>() / 304.8, q[1].Value<double>() / 304.8, q[2].Value<double>() / 304.8)).ToList();
                        var grid = new Dictionary<string, List<XYZ>>();
                        Func<double, double, string> gk = (x, y) => Math.Round(x / 0.5) + "," + Math.Round(y / 0.5);
                        foreach (var p in bz.Concat(ip)) { string k = gk(p.X, p.Y); if (!grid.ContainsKey(k)) grid[k] = new List<XYZ>(); grid[k].Add(p); }
                        Func<XYZ, XYZ> near = v =>
                        {
                            XYZ b = null; double bd = 0.2;
                            for (int dx = -1; dx <= 1; dx++) for (int dy = -1; dy <= 1; dy++)
                            {
                                List<XYZ> l; if (!grid.TryGetValue((Math.Round(v.X / 0.5) + dx) + "," + (Math.Round(v.Y / 0.5) + dy), out l)) continue;
                                foreach (var p in l) { double d = Math.Sqrt((p.X - v.X) * (p.X - v.X) + (p.Y - v.Y) * (p.Y - v.Y)); if (d < bd) { bd = d; b = p; } }
                            }
                            return b;
                        };
                        using (var t = new Transaction(doc, "加點整坡"))
                        {
                            t.Start(); q2(t);
                            var ed = f.GetSlabShapeEditor(); if (!ed.IsEnabled) { ed.Enable(); doc.Regenerate(); }
                            foreach (var p in ip)
                            {
                                try { ed.AddPoints(new List<XYZ> { new XYZ(p.X, p.Y, topZ) }); added++; }
                                catch { rejected.Add(new[] { Math.Round(p.X * 304.8), Math.Round(p.Y * 304.8) }); }
                            }
                            doc.Regenerate();
                            foreach (SlabShapeVertex v in ed.SlabShapeVertices.Cast<SlabShapeVertex>().ToList())
                            {
                                var p = near(v.Position); if (p == null) { vmiss++; continue; }
                                ed.ModifySubElement(v, p.Z - topZ); vset++;
                            }
                            doc.Regenerate();
                            if (t.Commit() != TransactionStatus.Committed) throw new Exception("整坡失敗: " + string.Join(" / ", fp.Errors));
                        }
                        foreach (SlabShapeVertex v in f.GetSlabShapeEditor().SlabShapeVertices) { var p = near(v.Position); if (p != null) maxErr = Math.Max(maxErr, Math.Abs(v.Position.Z - p.Z) * 304.8); }
                    }
                    catch (Exception ex) { fail = ex.Message; }
                    int w1 = fail == null ? doc.GetWarnings().Count : warn0;
                    if (fail != null || dryRun) tg.RollBack(); else tg.Assimilate();
                    results.Add(new { name = it["name"], success = fail == null, error = fail, newId, verticesSet = vset, verticesUnmatched = vmiss, pointsAdded = added, rejected = rejected.Count, rejectedSample = rejected.Take(5), maxErrMm = Math.Round(maxErr, 1), warnDelta = w1 - warn0 });
                }
            }
            return new { dryRun, results, warnings = doc.GetWarnings().Count };
        }

        /// <summary>
        /// repair_batch op "create_stairs"（單位 mm）：
        /// { baseLevel, topLevel, baseOffset?, topOffset?, type?, risers?, tread?, comments?, key?,
        ///   runs:[{start:[x,y], end:[x,y], width?, z?, justify?: left|center|right}],
        ///   landings?:[{auto:[i,j]} | {loop:[[x,y],...], z}],
        ///   railingType?, railingPosition?: treads|stringer }
        /// 梯段 z、平台 z 與回傳的梯段／平台高程都相對樓梯底（樓梯本身 baseElev 為絕對）；梯段 z 未給時接前一跑頂。
        /// 在 TransactionGroup 內執行，dryRun 時隨整組回滾。
        /// </summary>
        private object RepairCreateStairs(Document doc, JToken op, Dictionary<string, ElementId> keys)
        {
            var baseLv = FindLevelExact(doc, op["baseLevel"].Value<string>()) ?? throw new Exception("找不到底部樓層 " + op["baseLevel"]);
            var topLv = FindLevelExact(doc, op["topLevel"].Value<string>()) ?? throw new Exception("找不到頂部樓層 " + op["topLevel"]);
            var runsIn = op["runs"] as JArray ?? throw new Exception("create_stairs 需要 runs");
            ElementId typeId = null;
            if (op["type"] != null)
                typeId = new FilteredElementCollector(doc).OfClass(typeof(StairsType)).FirstOrDefault(x => x.Name == op["type"].Value<string>())?.Id ?? throw new Exception("找不到樓梯類型 " + op["type"]);
            ElementId railTypeId = null;
            if (op["railingType"] != null)
                railTypeId = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).FirstOrDefault(x => x.Name == op["railingType"].Value<string>())?.Id ?? throw new Exception("找不到欄杆類型 " + op["railingType"]);

            ElementId stairsId;
            var runIds = new List<ElementId>();
            var landingIds = new List<ElementId>();
            var fpScope = new RollbackOnError();
            using (var scope = new StairsEditScope(doc, "建立樓梯"))
            {
                stairsId = scope.Start(baseLv.Id, topLv.Id);
                using (var t = new Transaction(doc, "樓梯梯段與平台"))
                {
                    var fp = new RollbackOnError();
                    t.Start();
                    var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(fp); o.SetForcedModalHandling(false); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o);
                    var st = doc.GetElement(stairsId) as Stairs ?? throw new Exception("樓梯建立失敗");
                    if (typeId != null) st.ChangeTypeId(typeId);
                    if (op["baseOffset"] != null) st.get_Parameter(BuiltInParameter.STAIRS_BASE_OFFSET)?.Set(op["baseOffset"].Value<double>() / 304.8);
                    if (op["topOffset"] != null) st.get_Parameter(BuiltInParameter.STAIRS_TOP_OFFSET)?.Set(op["topOffset"].Value<double>() / 304.8);
                    if (op["risers"] != null) st.DesiredRisersNumber = op["risers"].Value<int>();
                    if (op["tread"] != null) st.ActualTreadDepth = op["tread"].Value<double>() / 304.8;
                    if (op["comments"] != null) st.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(op["comments"].Value<string>());
                    doc.Regenerate();
                    double z = st.BaseElevation;
                    foreach (JToken r in runsIn)
                    {
                        if (r["z"] != null) z = st.BaseElevation + r["z"].Value<double>() / 304.8;
                        XYZ a = Mm(r["start"]), b = Mm(r["end"]);
                        var just = (r["justify"]?.Value<string>() ?? "center").ToLowerInvariant();
                        var j = just == "left" ? StairsRunJustification.Left : just == "right" ? StairsRunJustification.Right : StairsRunJustification.Center;
                        var run = StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z)), j);
                        if (r["width"] != null) run.ActualRunWidth = r["width"].Value<double>() / 304.8;
                        doc.Regenerate();
                        runIds.Add(run.Id);
                        // run.TopElevation 是相對樓梯底的高程；梯段路徑 Z 要用絕對值
                        z = st.BaseElevation + run.TopElevation;
                    }
                    if (op["landings"] is JArray lands)
                        foreach (JToken l in lands)
                        {
                            if (l["auto"] is JArray pair)
                                landingIds.AddRange(StairsLanding.CreateAutomaticLanding(doc, runIds[pair[0].Value<int>()], runIds[pair[1].Value<int>()]));
                            else
                            {
                                var pts = ((JArray)l["loop"]).Select(Mm).ToList();
                                double lzRel = l["z"].Value<double>() / 304.8, lz = st.BaseElevation + lzRel;
                                var loop = new CurveLoop();
                                for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(new XYZ(pts[i].X, pts[i].Y, lz), new XYZ(pts[(i + 1) % pts.Count].X, pts[(i + 1) % pts.Count].Y, lz)));
                                // 平台高程參數與 StairsLanding.BaseElevation 同為相對樓梯底
                                landingIds.Add(StairsLanding.CreateSketchedLanding(doc, stairsId, loop, lzRel).Id);
                            }
                            doc.Regenerate();
                        }
                    if (t.Commit() != TransactionStatus.Committed) throw new Exception("create_stairs: " + string.Join(" / ", fp.Errors));
                }
                scope.Commit(fpScope);
            }
            if (fpScope.Errors.Count > 0 || !(doc.GetElement(stairsId) is Stairs stairs)) throw new Exception("create_stairs 提交失敗: " + string.Join(" / ", fpScope.Errors));

            // Revit 提交樓梯時會依預設自動產生欄杆；有指定 railingType 就改其類型，沒有自動欄杆才新建
            var railIds = stairs.GetAssociatedRailings().ToList();
            if (railTypeId != null)
                using (var t2 = new Transaction(doc, "樓梯欄杆"))
                {
                    var fp2 = new RollbackOnError();
                    t2.Start();
                    var o2 = t2.GetFailureHandlingOptions(); o2.SetFailuresPreprocessor(fp2); o2.SetForcedModalHandling(false); o2.SetClearAfterRollback(true); t2.SetFailureHandlingOptions(o2);
                    if (railIds.Count > 0) foreach (var rid in railIds) doc.GetElement(rid).ChangeTypeId(railTypeId);
                    else
                    {
                        var pos = (op["railingPosition"]?.Value<string>() ?? "treads") == "stringer" ? RailingPlacementPosition.Stringer : RailingPlacementPosition.Treads;
                        railIds.AddRange(Railing.Create(doc, stairsId, railTypeId, pos));
                    }
                    if (t2.Commit() != TransactionStatus.Committed) throw new Exception("樓梯欄杆: " + string.Join(" / ", fp2.Errors));
                }
            if (op["key"] != null) keys[op["key"].Value<string>()] = stairsId;
            Func<double, double> mm = v => Math.Round(v * 304.8, 1);
            return new
            {
                kind = "create_stairs",
                id = (long)stairsId.GetIdValue(),
                type = doc.GetElement(stairs.GetTypeId())?.Name,
                baseElev = mm(stairs.BaseElevation), topElev = mm(stairs.TopElevation), height = mm(stairs.Height),
                risers = stairs.ActualRisersNumber, desiredRisers = stairs.DesiredRisersNumber, riser = mm(stairs.ActualRiserHeight), tread = mm(stairs.ActualTreadDepth),
                runs = runIds.Select(i => doc.GetElement(i) as StairsRun).Select(r => new { id = (long)r.Id.GetIdValue(), risers = r.ActualRisersNumber, treads = r.ActualTreadsNumber, width = mm(r.ActualRunWidth), baseElev = mm(r.BaseElevation), topElev = mm(r.TopElevation) }).ToList(),
                landings = landingIds.Select(i => doc.GetElement(i) as StairsLanding).Select(l => new { id = (long)l.Id.GetIdValue(), elev = mm(l.BaseElevation) }).ToList(),
                railings = railIds.Select(i => (long)i.GetIdValue()).ToList()
            };
        }

        #endregion
    }
}
