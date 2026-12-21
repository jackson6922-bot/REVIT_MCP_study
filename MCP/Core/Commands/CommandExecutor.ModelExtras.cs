using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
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
        #region 模型擴充：載入族群、複製類型、座標建梁、含開口樓板、幾何接合、天花平面、明細表彙總

        private class OverwriteFamilyLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = false; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = false; return true; }
        }

        private static Transaction StartQuiet(Document doc, string name)
        {
            var t = new Transaction(doc, name);
            t.Start();
            var o = t.GetFailureHandlingOptions();
            o.SetFailuresPreprocessor(new WarningSwallower());
            t.SetFailureHandlingOptions(o);
            return t;
        }

        private static Level FindLevelExact(Document doc, string name)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            return levels.FirstOrDefault(l => l.Name == name);
        }

        private static XYZ Mm(JToken p)
        {
            var a = p as JArray;
            if (a != null) return new XYZ(a[0].Value<double>() / 304.8, a[1].Value<double>() / 304.8, (a.Count > 2 ? a[2].Value<double>() : 0) / 304.8);
            return new XYZ(p["x"].Value<double>() / 304.8, p["y"].Value<double>() / 304.8, (p["z"]?.Value<double>() ?? 0) / 304.8);
        }

        /// <summary>載入族群 RFA；typeNames 指定時以 LoadFamilySymbol 只載入這些類型（適用含類型目錄的族群）。</summary>
        private object LoadFamilyFile(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string path = parameters["path"]?.Value<string>() ?? throw new Exception("請提供 path");
            if (!System.IO.File.Exists(path)) throw new Exception("找不到檔案: " + path);
            var typeNames = (parameters["typeNames"] as JArray)?.Select(x => x.Value<string>()).ToList();
            var loaded = new List<object>();
            Family fam = null;
            using (Transaction t = StartQuiet(doc, "載入族群"))
            {
                if (typeNames != null && typeNames.Count > 0)
                {
                    foreach (string tn in typeNames)
                    {
                        bool ok = doc.LoadFamilySymbol(path, tn, new OverwriteFamilyLoadOptions(), out FamilySymbol s);
                        loaded.Add(new { Type = tn, Loaded = ok, SymbolId = s?.Id.GetIdValue() });
                        if (s != null) fam = s.Family;
                    }
                }
                else
                {
                    doc.LoadFamily(path, new OverwriteFamilyLoadOptions(), out fam);
                }
                t.Commit();
            }
            string famName = System.IO.Path.GetFileNameWithoutExtension(path);
            if (fam == null)
                fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => f.Name == famName);
            var symbols = fam == null ? new List<object>() : fam.GetFamilySymbolIds().Select(id => doc.GetElement(id) as FamilySymbol)
                .Select(s => (object)new { Id = s.Id.GetIdValue(), Name = s.Name, Category = s.Category?.Name }).ToList();
            return new { FamilyId = fam?.Id.GetIdValue(), FamilyName = fam?.Name, Requested = loaded, Symbols = symbols };
        }

        /// <summary>複製族群類型並設定類型參數（長度參數以 mm 輸入，其餘數值為內部單位，字串直接寫入）。已存在同名類型時直接改其參數。</summary>
        private object DuplicateFamilySymbol(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var items = parameters["items"] as JArray ?? new JArray(parameters);
            var results = new List<object>();
            using (Transaction t = StartQuiet(doc, "複製族群類型"))
            {
                foreach (JToken it in items)
                {
                    try
                    {
                        var src = doc.GetElement(it["symbolId"].Value<IdType>().ToElementId()) as ElementType ?? throw new Exception("symbolId 不是類型");
                        string newName = it["newName"].Value<string>();
                        ElementType target = null;
                        if (src is FamilySymbol fs)
                            target = fs.Family.GetFamilySymbolIds().Select(id => doc.GetElement(id) as ElementType).FirstOrDefault(s => s.Name == newName);
                        bool existed = target != null;
                        if (target == null) target = src.Duplicate(newName);
                        var set = new List<string>(); var miss = new List<string>();
                        if (it["parameters"] is JObject ps)
                        {
                            foreach (var kv in ps)
                            {
                                Parameter p = target.LookupParameter(kv.Key);
                                if (p == null || p.IsReadOnly) { miss.Add(kv.Key); continue; }
                                if (p.StorageType == StorageType.String) p.Set(kv.Value.Value<string>());
                                else if (p.StorageType == StorageType.Integer) p.Set(kv.Value.Value<int>());
                                else if (p.StorageType == StorageType.Double)
                                {
                                    double v = kv.Value.Value<double>();
                                    bool isLen = false;
                                    try { isLen = p.Definition.GetDataType() == SpecTypeId.Length; } catch { }
                                    p.Set(isLen ? v / 304.8 : v);
                                }
                                set.Add(kv.Key);
                            }
                        }
                        results.Add(new { Name = newName, TypeId = target.Id.GetIdValue(), Existed = existed, Set = set, Missing = miss, Success = true });
                    }
                    catch (Exception ex) { results.Add(new { Name = it["newName"]?.ToString(), Success = false, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { Results = results };
        }

        /// <summary>依座標建立結構梁：beams [{ typeId, levelName, start:[x,y,z], end:[x,y,z]（mm，世界座標，線為梁頂）, disallowJoins? , comments? }]</summary>
        private object CreateStructuralBeams(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var arr = parameters["beams"] as JArray ?? throw new Exception("請提供 beams");
            var results = new List<object>(); int ok = 0;
            using (Transaction t = StartQuiet(doc, "座標建立結構梁"))
            {
                foreach (JToken b in arr)
                {
                    try
                    {
                        var sym = doc.GetElement(b["typeId"].Value<IdType>().ToElementId()) as FamilySymbol ?? throw new Exception("typeId 不是 FamilySymbol");
                        if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                        Level lv = FindLevelExact(doc, b["levelName"].Value<string>()) ?? throw new Exception("找不到樓層 " + b["levelName"]);
                        XYZ p0 = Mm(b["start"]), p1 = Mm(b["end"]);
                        FamilyInstance fi = doc.Create.NewFamilyInstance(Line.CreateBound(p0, p1), sym, lv, StructuralType.Beam);
                        if (b["disallowJoins"]?.Value<bool>() == true)
                        {
                            StructuralFramingUtils.DisallowJoinAtEnd(fi, 0);
                            StructuralFramingUtils.DisallowJoinAtEnd(fi, 1);
                        }
                        if (b["comments"] != null) fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(b["comments"].Value<string>());
                        ok++;
                        results.Add(new { Id = fi.Id.GetIdValue(), Success = true });
                    }
                    catch (Exception ex) { results.Add(new { Success = false, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { Total = arr.Count, SuccessCount = ok, Results = results };
        }

        /// <summary>建立含開口的樓板：loops [[[x,y],...] 外框, [[x,y],...] 開口...]（mm），levelName，typeId 或 typeName，offsetMm，structural。</summary>
        private object CreateFloorWithOpenings(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var floors = parameters["floors"] as JArray ?? new JArray(parameters);
            var results = new List<object>();
            using (Transaction t = StartQuiet(doc, "建立樓板（含開口）"))
            {
                foreach (JToken f in floors)
                {
                    try
                    {
                        Level lv = FindLevelExact(doc, f["levelName"].Value<string>()) ?? throw new Exception("找不到樓層 " + f["levelName"]);
                        ElementId typeId;
                        if (f["typeId"] != null) typeId = f["typeId"].Value<IdType>().ToElementId();
                        else
                        {
                            string tn = f["typeName"]?.Value<string>() ?? throw new Exception("請提供 typeId 或 typeName");
                            var ft = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().Where(x => x.Name == tn).ToList();
                            if (ft.Count != 1) throw new Exception($"樓板類型「{tn}」找到 {ft.Count} 個");
                            typeId = ft[0].Id;
                        }
                        var loops = new List<CurveLoop>();
                        foreach (JArray loop in (JArray)f["loops"])
                        {
                            var pts = loop.Select(p => { var q = Mm(p); return new XYZ(q.X, q.Y, lv.Elevation); }).ToList();
                            var cl = new CurveLoop();
                            for (int i = 0; i < pts.Count; i++) cl.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                            loops.Add(cl);
                        }
                        Floor fl = Floor.Create(doc, loops, typeId, lv.Id, f["structural"]?.Value<bool>() ?? false, null, 0);
                        if (f["offsetMm"] != null) fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.Set(f["offsetMm"].Value<double>() / 304.8);
                        if (f["comments"] != null) fl.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(f["comments"].Value<string>());
                        results.Add(new { Id = fl.Id.GetIdValue(), Success = true });
                    }
                    catch (Exception ex) { results.Add(new { Success = false, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { Results = results };
        }

        private static BuiltInCategory ParseCategory(string c)
        {
            switch (c.Replace(" ", "").ToLowerInvariant())
            {
                case "floors": case "ost_floors": return BuiltInCategory.OST_Floors;
                case "structuralframing": case "ost_structuralframing": return BuiltInCategory.OST_StructuralFraming;
                case "structuralcolumns": case "ost_structuralcolumns": return BuiltInCategory.OST_StructuralColumns;
                case "columns": case "ost_columns": return BuiltInCategory.OST_Columns;
                case "walls": case "ost_walls": return BuiltInCategory.OST_Walls;
                case "structuralfoundation": case "ost_structuralfoundation": return BuiltInCategory.OST_StructuralFoundation;
                case "roofs": case "ost_roofs": return BuiltInCategory.OST_Roofs;
                default:
                    if (Enum.TryParse(c, out BuiltInCategory b)) return b;
                    throw new Exception("不支援的品類: " + c);
            }
        }

        /// <summary>
        /// 批次幾何接合：A 品類每個元素與實體相交的 B 品類元素接合；cutter = "B"（預設，B 切 A，例如梁切樓板）或 "A"。
        /// 可用 levelNames 限定 A 元素所在樓層、elementIds 直接指定 A 元素。dryRun 只計數。
        /// </summary>
        private object JoinGeometryBatch(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var catsA = (parameters["categoriesA"] as JArray)?.Select(x => ParseCategory(x.Value<string>())).ToList() ?? new List<BuiltInCategory> { BuiltInCategory.OST_Floors };
            var catsB = (parameters["categoriesB"] as JArray)?.Select(x => ParseCategory(x.Value<string>())).ToList() ?? new List<BuiltInCategory> { BuiltInCategory.OST_StructuralFraming };
            var levelNames = (parameters["levelNames"] as JArray)?.Select(x => x.Value<string>()).ToList();
            var ids = (parameters["elementIds"] as JArray)?.Select(x => x.Value<IdType>().ToElementId()).ToList();
            string cutter = parameters["cutter"]?.Value<string>() ?? "B";
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            int maxPairs = parameters["maxPairs"]?.Value<int>() ?? 20000;

            List<Element> A;
            if (ids != null) A = ids.Select(i => doc.GetElement(i)).Where(e => e != null).ToList();
            else
            {
                A = new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(catsA)).WhereElementIsNotElementType().ToList();
                if (levelNames != null)
                {
                    var lvIds = new HashSet<IdType>(new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => levelNames.Contains(l.Name)).Select(l => l.Id.GetIdValue()));
                    A = A.Where(e => lvIds.Contains(e.LevelId.GetIdValue()) ||
                        (e.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)?.AsElementId() is ElementId b && lvIds.Contains(b.GetIdValue())) ||
                        (e.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)?.AsElementId() is ElementId r && lvIds.Contains(r.GetIdValue()))).ToList();
                }
            }
            var catBFilter = new ElementMulticategoryFilter(catsB);
            int joined = 0, already = 0, switched = 0, failed = 0, pairs = 0;
            var errors = new List<string>();
            var perA = new List<object>();
            using (Transaction t = StartQuiet(doc, "批次幾何接合"))
            {
                foreach (Element a in A)
                {
                    if (pairs >= maxPairs) break;
                    BoundingBoxXYZ bb = a.get_BoundingBox(null);
                    if (bb == null) continue;
                    double tol = 0.05;
                    var ol = new Outline(bb.Min - new XYZ(tol, tol, tol), bb.Max + new XYZ(tol, tol, tol));
                    List<Element> cand;
                    try
                    {
                        cand = new FilteredElementCollector(doc).WherePasses(catBFilter).WhereElementIsNotElementType()
                            .WherePasses(new BoundingBoxIntersectsFilter(ol)).WherePasses(new ElementIntersectsElementFilter(a)).ToList();
                    }
                    catch { continue; }
                    int n = 0;
                    foreach (Element b in cand)
                    {
                        if (b.Id == a.Id) continue;
                        pairs++;
                        try
                        {
                            if (JoinGeometryUtils.AreElementsJoined(doc, a, b)) already++;
                            else if (!dryRun) { JoinGeometryUtils.JoinGeometry(doc, a, b); joined++; n++; }
                            else { joined++; n++; }
                            if (!dryRun)
                            {
                                Element cut = cutter == "A" ? a : b, other = cutter == "A" ? b : a;
                                if (!JoinGeometryUtils.IsCuttingElementInJoin(doc, cut, other)) { JoinGeometryUtils.SwitchJoinOrder(doc, a, b); switched++; }
                            }
                        }
                        catch (Exception ex) { failed++; if (errors.Count < 20) errors.Add($"{a.Id.GetIdValue()}-{b.Id.GetIdValue()}: {ex.Message}"); }
                    }
                    if (n > 0 && perA.Count < 50) perA.Add(new { A = a.Id.GetIdValue(), Joined = n });
                }
                if (dryRun) t.RollBack(); else t.Commit();
            }
            return new { ElementsA = A.Count, Pairs = pairs, Joined = joined, AlreadyJoined = already, Switched = switched, Failed = failed, Errors = errors, Sample = perA, DryRun = dryRun };
        }

        /// <summary>建立天花板平面：typeName（新視圖類型名稱，由既有 CeilingPlan 類型複製；已存在則沿用），views [{ levelName, viewName }]，scale。</summary>
        private object CreateCeilingPlans(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var vfts = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().Where(v => v.ViewFamily == ViewFamily.CeilingPlan).ToList();
            if (vfts.Count == 0) throw new Exception("專案中沒有任何天花板平面（CeilingPlan）視圖類型可供複製");
            string typeName = parameters["typeName"]?.Value<string>();
            int scale = parameters["scale"]?.Value<int>() ?? 0;
            var results = new List<object>();
            ViewFamilyType vft;
            bool createdType = false;
            using (Transaction t = StartQuiet(doc, "建立天花板平面"))
            {
                vft = typeName == null ? vfts[0] : vfts.FirstOrDefault(v => v.Name == typeName);
                if (vft == null) { vft = vfts[0].Duplicate(typeName) as ViewFamilyType; createdType = true; }
                var existing = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name));
                foreach (JToken it in (parameters["views"] as JArray ?? new JArray()))
                {
                    string ln = it["levelName"].Value<string>(), vn = it["viewName"]?.Value<string>();
                    try
                    {
                        if (vn != null && existing.Contains(vn)) { results.Add(new { View = vn, Success = false, Error = "同名視圖已存在" }); continue; }
                        Level lv = FindLevelExact(doc, ln) ?? throw new Exception("找不到樓層 " + ln);
                        ViewPlan vp = ViewPlan.Create(doc, vft.Id, lv.Id);
                        if (vn != null) vp.Name = vn;
                        if (scale > 0) try { vp.Scale = scale; } catch { }
                        results.Add(new { View = vp.Name, ViewId = vp.Id.GetIdValue(), Level = ln, Success = true });
                    }
                    catch (Exception ex) { results.Add(new { View = vn, Level = ln, Success = false, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { ViewFamilyTypeId = vft.Id.GetIdValue(), ViewFamilyTypeName = vft.Name, CreatedType = createdType, Results = results };
        }

        /// <summary>
        /// 修改明細表定義：itemize（false = 依排序群組彙總）、groupBy（欄位名稱，依序排序/群組）、addCount（加入「數量」欄）、
        /// removeFields（移除欄位）、grandTotal（顯示總計）。
        /// </summary>
        private object ModifyScheduleDefinition(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            ViewSchedule vs = null;
            if (parameters["scheduleId"] != null) vs = doc.GetElement(parameters["scheduleId"].Value<IdType>().ToElementId()) as ViewSchedule;
            else if (parameters["scheduleName"] != null) { string n = parameters["scheduleName"].Value<string>(); vs = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().FirstOrDefault(v => v.Name == n); }
            if (vs == null) throw new Exception("找不到明細表");
            var def = vs.Definition;
            var log = new List<string>();
            using (Transaction t = StartQuiet(doc, "修改明細表"))
            {
                Func<string, ScheduleField> fieldByName = (n) =>
                {
                    for (int i = 0; i < def.GetFieldCount(); i++) { var f = def.GetField(i); if (f.GetName() == n || f.ColumnHeading == n) return f; }
                    return null;
                };
                foreach (string rn in (parameters["removeFields"] as JArray)?.Select(x => x.Value<string>()) ?? Enumerable.Empty<string>())
                {
                    var f = fieldByName(rn);
                    if (f != null) { def.RemoveField(f.FieldId); log.Add("removed " + rn); } else log.Add("not found " + rn);
                }
                foreach (string an in (parameters["addFields"] as JArray)?.Select(x => x.Value<string>()) ?? Enumerable.Empty<string>())
                {
                    if (fieldByName(an) != null) continue;
                    var sf = def.GetSchedulableFields().FirstOrDefault(s => s.GetName(doc) == an);
                    if (sf != null) { def.AddField(sf); log.Add("added " + an); } else log.Add("not schedulable " + an);
                }
                if (parameters["addCount"]?.Value<bool>() == true && !Enumerable.Range(0, def.GetFieldCount()).Any(i => def.GetField(i).FieldType == ScheduleFieldType.Count))
                {
                    var cf = def.AddField(ScheduleFieldType.Count);
                    if (parameters["countHeading"] != null) cf.ColumnHeading = parameters["countHeading"].Value<string>();
                    log.Add("added count");
                }
                if (parameters["groupBy"] is JArray gb)
                {
                    def.ClearSortGroupFields();
                    foreach (string g in gb.Select(x => x.Value<string>()))
                    {
                        var f = fieldByName(g);
                        if (f == null) { log.Add("group field not found " + g); continue; }
                        def.AddSortGroupField(new ScheduleSortGroupField(f.FieldId, ScheduleSortOrder.Ascending));
                        log.Add("sort " + g);
                    }
                }
                if (parameters["itemize"] != null) def.IsItemized = parameters["itemize"].Value<bool>();
                if (parameters["grandTotal"] != null) { def.ShowGrandTotal = parameters["grandTotal"].Value<bool>(); if (def.ShowGrandTotal) def.ShowGrandTotalCount = true; }
                if (parameters["newName"] != null) vs.Name = parameters["newName"].Value<string>();
                t.Commit();
            }
            var fields = Enumerable.Range(0, def.GetFieldCount()).Select(i => def.GetField(i).GetName()).ToList();
            int rows = 0;
            try { rows = vs.GetTableData().GetSectionData(SectionType.Body).NumberOfRows; } catch { }
            return new { ScheduleId = vs.Id.GetIdValue(), Name = vs.Name, Itemized = def.IsItemized, Fields = fields, BodyRows = rows, Log = log };
        }

        /// <summary>列出族群類型：category（BuiltInCategory 名或常用名）、familyName（部分比對）。</summary>
        private object ListFamilySymbolsEx(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var col = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol));
            string c = parameters["category"]?.Value<string>();
            if (c != null) col = col.OfCategory(ParseCategoryLoose(c));
            string fam = parameters["familyName"]?.Value<string>();
            var list = col.Cast<FamilySymbol>().Where(s => fam == null || s.FamilyName.Contains(fam))
                .Select(s => new { Id = s.Id.GetIdValue(), Family = s.FamilyName, Name = s.Name, Category = s.Category?.Name }).ToList();
            return new { Count = list.Count, Symbols = list };
        }

        /// <summary>
        /// 放置以牆為主體的族群（例如鋼筋籠梯）：placements [{ typeId, x, y, z（mm 世界座標）, levelName, hostWallId?（省略時取 levelName 樓層上距點最近的牆）, parameters?: { 名稱: 值（長度 mm） }, comments? }]
        /// </summary>
        private object PlaceHostedFamily(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var arr = parameters["placements"] as JArray ?? throw new Exception("請提供 placements");
            var results = new List<object>();
            using (Transaction t = StartQuiet(doc, "放置牆主體族群"))
            {
                foreach (JToken p in arr)
                {
                    try
                    {
                        var sym = doc.GetElement(p["typeId"].Value<IdType>().ToElementId()) as FamilySymbol ?? throw new Exception("typeId 不是 FamilySymbol");
                        if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                        Level lv = FindLevelExact(doc, p["levelName"].Value<string>()) ?? throw new Exception("找不到樓層");
                        XYZ pt = Mm(p);
                        Wall host = null;
                        if (p["hostWallId"] != null) host = doc.GetElement(p["hostWallId"].Value<IdType>().ToElementId()) as Wall;
                        else
                        {
                            double best = double.MaxValue;
                            foreach (Wall w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
                            {
                                if (w.LevelId != lv.Id || w.WallType.Kind != WallKind.Basic) continue;
                                var lc = (w.Location as LocationCurve)?.Curve; if (lc == null) continue;
                                var pr = lc.Project(new XYZ(pt.X, pt.Y, lc.GetEndPoint(0).Z)); if (pr == null) continue;
                                double d = pr.XYZPoint.DistanceTo(new XYZ(pt.X, pt.Y, lc.GetEndPoint(0).Z));
                                if (d < best) { best = d; host = w; }
                            }
                            if (best > 1500 / 304.8) host = null;
                        }
                        if (host == null) throw new Exception("找不到 1.5 m 內的基本牆作為主體");
                        var hc = (host.Location as LocationCurve).Curve;
                        var proj = hc.Project(new XYZ(pt.X, pt.Y, hc.GetEndPoint(0).Z)).XYZPoint;
                        var place = new XYZ(proj.X, proj.Y, pt.Z);
                        FamilyInstance fi = doc.Create.NewFamilyInstance(place, sym, host, lv, StructuralType.NonStructural);
                        doc.Regenerate();
                        // face the side where the requested point lies
                        XYZ side = new XYZ(pt.X - proj.X, pt.Y - proj.Y, 0);
                        if (side.GetLength() > 1e-3 && fi.CanFlipFacing && fi.FacingOrientation.DotProduct(side) < 0) { fi.flipFacing(); }
                        var set = new List<string>();
                        if (p["parameters"] is JObject ps)
                            foreach (var kv in ps)
                            {
                                Parameter q = fi.LookupParameter(kv.Key); if (q == null || q.IsReadOnly) continue;
                                if (q.StorageType == StorageType.Double) { bool len = false; try { len = q.Definition.GetDataType() == SpecTypeId.Length; } catch { } q.Set(len ? kv.Value.Value<double>() / 304.8 : kv.Value.Value<double>()); }
                                else if (q.StorageType == StorageType.Integer) q.Set(kv.Value.Value<int>());
                                else if (q.StorageType == StorageType.String) q.Set(kv.Value.Value<string>());
                                set.Add(kv.Key);
                            }
                        if (p["comments"] != null) fi.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(p["comments"].Value<string>());
                        doc.Regenerate();
                        var bb = fi.get_BoundingBox(null);
                        results.Add(new { Id = fi.Id.GetIdValue(), Host = host.Id.GetIdValue(), Set = set, Success = true,
                            BBox = bb == null ? null : new[] { bb.Min.X * 304.8, bb.Min.Y * 304.8, bb.Min.Z * 304.8, bb.Max.X * 304.8, bb.Max.Y * 304.8, bb.Max.Z * 304.8 }.Select(v => Math.Round(v)).ToArray() });
                    }
                    catch (Exception ex) { results.Add(new { Success = false, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { Results = results };
        }

        private static BuiltInCategory ParseCategoryLoose(string c)
        {
            switch (c.Replace(" ", "").ToLowerInvariant())
            {
                case "specialtyequipment": return BuiltInCategory.OST_SpecialityEquipment;
                case "genericmodels": return BuiltInCategory.OST_GenericModel;
                case "doors": return BuiltInCategory.OST_Doors;
                case "windows": return BuiltInCategory.OST_Windows;
                default: return ParseCategory(c);
            }
        }

        #endregion
    }
}

