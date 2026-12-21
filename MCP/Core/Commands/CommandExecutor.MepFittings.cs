using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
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
    /// <summary>單一操作用：刪除警告；只要有錯誤就整筆回滾（不顯示對話框、不刪元素），並記下錯誤文字。</summary>
    internal class RollbackOnErrorPreprocessor : IFailuresPreprocessor
    {
        public string LastError;
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            bool err = false;
            foreach (var f in a.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning) { a.DeleteWarning(f); continue; }
                err = true; if (LastError == null) LastError = f.GetDescriptionText();
            }
            return err ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    public partial class CommandExecutor
    {
        #region MEP 管件：get_routing_preferences / set_routing_preferences / change_mep_curve_type / connect_mep_fittings

        private static readonly RoutingPreferenceRuleGroupType[] RpGroups =
        {
            RoutingPreferenceRuleGroupType.Segments, RoutingPreferenceRuleGroupType.Elbows, RoutingPreferenceRuleGroupType.Junctions,
            RoutingPreferenceRuleGroupType.Crosses, RoutingPreferenceRuleGroupType.Transitions, RoutingPreferenceRuleGroupType.Unions,
            RoutingPreferenceRuleGroupType.MechanicalJoints, RoutingPreferenceRuleGroupType.Caps
        };

        private static object DescribeRouting(Document doc, MEPCurveType t)
        {
            var rpm = t.RoutingPreferenceManager;
            var groups = new Dictionary<string, object>();
            foreach (var g in RpGroups)
            {
                var rules = new List<object>();
                int n = rpm.GetNumberOfRules(g);
                for (int i = 0; i < n; i++)
                {
                    var r = rpm.GetRule(g, i);
                    var part = doc.GetElement(r.MEPPartId);
                    string partName = part is FamilySymbol fs ? fs.FamilyName + " : " + fs.Name : part?.Name;
                    var crit = new List<object>();
                    for (int k = 0; k < r.NumberOfCriteria; k++)
                        if (r.GetCriterion(k) is PrimarySizeCriterion ps)
                            crit.Add(new { MinMm = Math.Round(ps.MinimumSize * 304.8, 1), MaxMm = Math.Round(ps.MaximumSize * 304.8, 1) });
                    rules.Add(new { PartId = r.MEPPartId.GetIdValue(), Part = partName, r.Description, Size = crit });
                }
                groups[g.ToString()] = rules;
            }
            return new { TypeId = t.Id.GetIdValue(), t.Name, Class = t.GetType().Name, PreferredJunction = rpm.PreferredJunctionType.ToString(), Groups = groups };
        }

        /// <summary>get_routing_preferences：typeIds[]（省略時列出全部管類型與風管類型）。</summary>
        private object GetRoutingPreferences(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var ids = (parameters?["typeIds"] as JArray)?.Select(x => x.Value<IdType>()).ToList();
            IEnumerable<MEPCurveType> types = ids != null && ids.Count > 0
                ? ids.Select(i => doc.GetElement(i.ToElementId()) as MEPCurveType).Where(x => x != null)
                : new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<MEPCurveType>()
                    .Concat(new FilteredElementCollector(doc).OfClass(typeof(DuctType)).Cast<MEPCurveType>());
            return new { Types = types.Select(t => DescribeRouting(doc, t)).ToList() };
        }

        /// <summary>
        /// set_routing_preferences：items[{ typeId, newName?（給了就先複製，同名已存在則沿用）, preferredJunction?: Tee|Tap,
        ///   groups: { Elbows:[{ symbolId, minMm?, maxMm? }], Junctions:[...], Transitions:[...], Unions:[...], Crosses:[...], Caps:[...] } }]
        /// 有列出的群組會先清空再依序加入；未列出的群組（含 Segments）保持不變。
        /// </summary>
        private object SetRoutingPreferences(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var items = parameters["items"] as JArray ?? throw new Exception("請提供 items");
            var results = new List<object>();
            using (Transaction t = StartQuiet(doc, "設定佈管偏好"))
            {
                foreach (JToken it in items)
                {
                    try
                    {
                        var src = doc.GetElement(it["typeId"].Value<IdType>().ToElementId()) as MEPCurveType ?? throw new Exception("typeId 不是管／風管類型");
                        MEPCurveType target = src;
                        string newName = it["newName"]?.Value<string>();
                        bool existed = false;
                        if (!string.IsNullOrEmpty(newName))
                        {
                            target = new FilteredElementCollector(doc).OfClass(src.GetType()).Cast<MEPCurveType>()
                                .FirstOrDefault(x => x.Name == newName && x.FamilyName == src.FamilyName);
                            existed = target != null;
                            if (target == null) target = (MEPCurveType)src.Duplicate(newName);
                        }
                        var rpm = target.RoutingPreferenceManager;
                        string pj = it["preferredJunction"]?.Value<string>();
                        if (pj != null) rpm.PreferredJunctionType = (PreferredJunctionType)Enum.Parse(typeof(PreferredJunctionType), pj, true);
                        var set = new List<string>();
                        if (it["groups"] is JObject gs)
                        {
                            foreach (var kv in gs)
                            {
                                var g = (RoutingPreferenceRuleGroupType)Enum.Parse(typeof(RoutingPreferenceRuleGroupType), kv.Key, true);
                                if (g == RoutingPreferenceRuleGroupType.Segments) throw new Exception("本工具不改 Segments 群組");
                                while (rpm.GetNumberOfRules(g) > 0) rpm.RemoveRule(g, 0);
                                foreach (JToken r in (JArray)kv.Value)
                                {
                                    var sid = r["symbolId"].Value<IdType>().ToElementId();
                                    var sym = doc.GetElement(sid) as FamilySymbol ?? throw new Exception($"symbolId {sid.GetIdValue()} 不是族群類型");
                                    if (!sym.IsActive) sym.Activate();
                                    var rule = new RoutingPreferenceRule(sid, r["description"]?.Value<string>() ?? sym.FamilyName);
                                    double mn = r["minMm"]?.Value<double>() ?? -1, mx = r["maxMm"]?.Value<double>() ?? -1;
                                    if (mn >= 0 || mx >= 0)
                                        rule.AddCriterion(new PrimarySizeCriterion(mn >= 0 ? mn / 304.8 : 0, mx >= 0 ? mx / 304.8 : 1000));
                                    else rule.AddCriterion(PrimarySizeCriterion.All());
                                    rpm.AddRule(g, rule);
                                }
                                set.Add(kv.Key + "×" + ((JArray)kv.Value).Count);
                            }
                        }
                        results.Add(new { Success = true, TypeId = target.Id.GetIdValue(), target.Name, Existed = existed, Set = set });
                    }
                    catch (Exception ex) { results.Add(new { Success = false, Name = it["newName"]?.ToString(), Error = ex.Message }); }
                }
                var st = t.Commit();
                return new { Status = st.ToString(), Results = results };
            }
        }

        /// <summary>change_mep_curve_type：{ category: pipe|duct, newTypeId, systemTypeId?, levelName?, elementIds? } 批次更換管／風管類型。</summary>
        private object ChangeMepCurveType(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool isPipe = (parameters["category"]?.Value<string>() ?? "pipe").ToLower() == "pipe";
            var newType = parameters["newTypeId"].Value<IdType>().ToElementId();
            var curves = CollectMepCurves(doc, parameters, isPipe);
            int changed = 0, failed = 0; string firstErr = null;
            using (Transaction t = StartQuiet(doc, "更換管類型"))
            {
                foreach (var c in curves)
                {
                    if (c.GetTypeId() == newType) continue;
                    try { c.ChangeTypeId(newType); changed++; }
                    catch (Exception ex) { failed++; firstErr = firstErr ?? ex.Message; }
                }
                var st = t.Commit();
                return new { Status = st.ToString(), Matched = curves.Count, Changed = changed, Failed = failed, FirstError = firstErr };
            }
        }

        private static List<MEPCurve> CollectMepCurves(Document doc, JObject p, bool isPipe)
        {
            IEnumerable<MEPCurve> q;
            if (p["elementIds"] is JArray ids && ids.Count > 0)
                q = ids.Select(i => doc.GetElement(i.Value<IdType>().ToElementId()) as MEPCurve).Where(x => x != null);
            else
                q = new FilteredElementCollector(doc).OfClass(isPipe ? typeof(Pipe) : typeof(Duct)).Cast<MEPCurve>();
            string lv = p["levelName"]?.Value<string>();
            if (!string.IsNullOrEmpty(lv)) q = q.Where(c => c.ReferenceLevel?.Name == lv);
            var sys = p["systemTypeId"]?.Value<IdType>();
            if (sys != null) q = q.Where(c => SysTypeOf(c).GetIdValue() == sys.Value);
            return q.ToList();
        }

        private static ElementId SysTypeOf(MEPCurve c)
        {
            var bip = c is Pipe ? BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM : BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM;
            return c.get_Parameter(bip)?.AsElementId() ?? ElementId.InvalidElementId;
        }

        // ---------- connect_mep_fittings ----------
        private class FreeEnd
        {
            public MEPCurve C; public ElementId Id; public XYZ P; public XYZ Dir; public XYZ Other; public double Z;
            public ElementId Sys; public double S1, S2; // pipe: S1=diameter; duct: S1=width,S2=height (ft)
        }

        private static (double, double) SizeOf(MEPCurve c)
        {
            if (c is Pipe) return (c.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)?.AsDouble() ?? 0, 0);
            double w = c.get_Parameter(BuiltInParameter.RBS_CURVE_WIDTH_PARAM)?.AsDouble() ?? 0;
            double h = c.get_Parameter(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM)?.AsDouble() ?? 0;
            if (w == 0) w = h = c.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM)?.AsDouble() ?? 0;
            return (w, h);
        }

        private static List<FreeEnd> FreeEnds(List<MEPCurve> curves, double zTol)
        {
            var res = new List<FreeEnd>();
            foreach (var c in curves)
            {
                if (!c.IsValidObject) continue;
                var ln = (c.Location as LocationCurve)?.Curve as Line;
                if (ln == null) continue;
                XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
                if (Math.Abs(a.Z - b.Z) > zTol) continue; // 只處理水平管
                var (s1, s2) = SizeOf(c); var sys = SysTypeOf(c);
                foreach (Connector cn in c.ConnectorManager.Connectors)
                {
                    if (cn.ConnectorType != ConnectorType.End || cn.IsConnected) continue;
                    bool atB = cn.Origin.DistanceTo(b) < cn.Origin.DistanceTo(a);
                    XYZ p = atB ? b : a, o = atB ? a : b;
                    var d = new XYZ(p.X - o.X, p.Y - o.Y, 0);
                    if (d.GetLength() < 1e-6) continue;
                    res.Add(new FreeEnd { C = c, Id = c.Id, P = p, Other = o, Dir = d.Normalize(), Z = p.Z, Sys = sys, S1 = s1, S2 = s2 });
                }
            }
            return res;
        }

        private static bool SameSize(FreeEnd a, FreeEnd b) => Math.Abs(a.S1 - b.S1) < 0.004 && Math.Abs(a.S2 - b.S2) < 0.004;
        private static double Cross2(XYZ a, XYZ b) => a.X * b.Y - a.Y * b.X;
        private static double Dot2(XYZ a, XYZ b) => a.X * b.X + a.Y * b.Y;

        /// <summary>兩條無限直線（XY）交點參數：P + t·dA = Q + s·dB。平行時回 false。</summary>
        private static bool Intersect2(XYZ p, XYZ dA, XYZ q, XYZ dB, out double t, out double s)
        {
            double den = Cross2(dA, dB); t = s = 0;
            if (Math.Abs(den) < 1e-9) return false;
            var w = new XYZ(q.X - p.X, q.Y - p.Y, 0);
            t = Cross2(w, dB) / den; s = Cross2(w, dA) / den;
            return true;
        }

        private static void SetEnd(MEPCurve c, XYZ keep, XYZ newEnd)
        {
            // 保持原本的曲線方向（起點仍為起點），否則另一端已接的管件會因接頭對調而斷開
            var lc = (LocationCurve)c.Location;
            var cur = lc.Curve;
            var ne = new XYZ(newEnd.X, newEnd.Y, keep.Z);
            bool keepIsStart = cur.GetEndPoint(0).DistanceTo(keep) <= cur.GetEndPoint(1).DistanceTo(keep);
            lc.Curve = keepIsStart ? Line.CreateBound(keep, ne) : Line.CreateBound(ne, keep);
        }

        private static Connector EndConnectorAt(MEPCurve c, XYZ p)
        {
            Connector best = null; double bd = double.MaxValue;
            foreach (Connector cn in c.ConnectorManager.Connectors)
            {
                if (cn.ConnectorType != ConnectorType.End) continue;
                double d = cn.Origin.DistanceTo(p); if (d < bd) { bd = d; best = cn; }
            }
            return best;
        }

        private static bool OnSegment2(XYZ x, Line ln, double margin)
        {
            XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
            var ab = new XYZ(b.X - a.X, b.Y - a.Y, 0); double L = ab.GetLength();
            if (L < 1e-6) return false;
            double u = Dot2(new XYZ(x.X - a.X, x.Y - a.Y, 0), ab) / L;
            return u >= margin && u <= L - margin;
        }

        /// <summary>
        /// connect_mep_fittings：在既有的管或風管之間補管件。
        /// { category: pipe|duct, levelName?, systemTypeId?, maxGapMm=1500, maxTrimMm=300, zTolMm=30, minAngleDeg=10,
        ///   merge=true, elbows=true, transitions=true, tees=true, dryRun=false, timeBudgetSec=240, excludePoints?:[[x,y],...] }
        /// 第 0 輪：同管徑、同系統、共線相對的兩段 → 合併為一段（另一段刪除）。
        /// 第 1 輪：兩個自由端延伸／修剪到交點 → 彎頭；共線但管徑不同 → 兩端移到中點 → 變徑。
        /// 第 2 輪：自由端垂直指向另一段管身 → 延伸到管身、打斷該管 → 三通。
        /// 每個操作各自一個交易，錯誤即回滾該筆；整批包在 TransactionGroup 中（一次復原）。
        /// </summary>
        private object ConnectMepFittings(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool isPipe = (parameters["category"]?.Value<string>() ?? "pipe").ToLower() == "pipe";
            double maxGap = (parameters["maxGapMm"]?.Value<double>() ?? 1500) / 304.8;
            double maxTrim = (parameters["maxTrimMm"]?.Value<double>() ?? 300) / 304.8;
            double zTol = (parameters["zTolMm"]?.Value<double>() ?? 30) / 304.8;
            double minAng = (parameters["minAngleDeg"]?.Value<double>() ?? 10) * Math.PI / 180;
            bool doMerge = parameters["merge"]?.Value<bool>() ?? true, doElbow = parameters["elbows"]?.Value<bool>() ?? true;
            bool doTrans = parameters["transitions"]?.Value<bool>() ?? true, doTee = parameters["tees"]?.Value<bool>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            double budget = parameters["timeBudgetSec"]?.Value<double>() ?? 240;
            var elbowFallbacks = (parameters["elbowFallbackSymbolIds"] as JArray)?.Select(x => x.Value<IdType>().ToElementId()).ToList() ?? new List<ElementId>();
            var excl = (parameters["excludePoints"] as JArray)?.Select(a => new XYZ(a[0].Value<double>() / 304.8, a[1].Value<double>() / 304.8, 0)).ToList() ?? new List<XYZ>();
            bool Excluded(XYZ p) => excl.Any(e => Math.Abs(e.X - p.X) < 0.02 && Math.Abs(e.Y - p.Y) < 0.02);
            double lateralTol = 30 / 304.8;
            double cosPar = Math.Cos(minAng);

            var curves = CollectMepCurves(doc, parameters, isPipe);
            var curveIds = curves.Select(c => c.Id).ToList();
            void Refresh() => curves = curveIds.Select(id => doc.GetElement(id) as MEPCurve).Where(x => x != null).ToList();
            var sw = Stopwatch.StartNew();
            var cand = new Dictionary<string, int>(); var done = new Dictionary<string, int>(); var fail = new Dictionary<string, int>();
            var errs = new List<string>(); var failedPts = new List<double[]>();
            void Inc(Dictionary<string, int> d, string k) { d[k] = d.TryGetValue(k, out var v) ? v + 1 : 1; }
            bool incomplete = false; string fatal = null;

            // 依序嘗試 bodies（每次各自一個交易），第一個成功即停止；全部失敗才計入失敗。
            bool RunOp(string kind, XYZ at, params Action[] bodies)
            {
                if (dryRun) return true;
                string err = null;
                for (int i = 0; i < bodies.Length; i++)
                {
                    var pre = new RollbackOnErrorPreprocessor();
                    using (var t = new Transaction(doc, "MEP 管件 " + kind))
                    {
                        t.Start();
                        var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(pre); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o);
                        err = null;
                        try { bodies[i](); }
                        catch (Exception ex) { err = ex.Message; }
                        if (err != null) { t.RollBack(); }
                        else
                        {
                            var st = t.Commit();
                            if (st != TransactionStatus.Committed) err = pre.LastError ?? ("交易狀態 " + st);
                        }
                    }
                    if (err == null) { Inc(done, kind); if (i > 0) Inc(done, kind + "_fallback" + i); return true; }
                }
                Inc(fail, kind); if (errs.Count < 15) errs.Add(kind + ": " + err);
                failedPts.Add(new[] { Math.Round(at.X * 304.8), Math.Round(at.Y * 304.8) });
                return false;
            }

            // 自由端的空間索引（XY 格點）
            Dictionary<(long, long), List<FreeEnd>> Grid(List<FreeEnd> ends)
            {
                var g = new Dictionary<(long, long), List<FreeEnd>>();
                foreach (var e in ends)
                {
                    var k = ((long)Math.Floor(e.P.X / maxGap), (long)Math.Floor(e.P.Y / maxGap));
                    if (!g.TryGetValue(k, out var l)) g[k] = l = new List<FreeEnd>(); l.Add(e);
                }
                return g;
            }
            IEnumerable<FreeEnd> Near(Dictionary<(long, long), List<FreeEnd>> g, XYZ p)
            {
                long kx = (long)Math.Floor(p.X / maxGap), ky = (long)Math.Floor(p.Y / maxGap);
                for (long dx = -1; dx <= 1; dx++) for (long dy = -1; dy <= 1; dy++)
                        if (g.TryGetValue((kx + dx, ky + dy), out var l)) foreach (var e in l) yield return e;
            }
            bool Compatible(FreeEnd a, FreeEnd b) => a.Id != b.Id && a.Sys == b.Sys && Math.Abs(a.Z - b.Z) <= zTol;

            using (var tg = new TransactionGroup(doc, "MEP 補管件"))
            {
                tg.Start();
                try {

                // ---- 第 0 輪：共線同管徑合併
                if (doMerge)
                {
                    for (int iter = 0; iter < 10 && !incomplete; iter++)
                    {
                        var ends = FreeEnds(curves, zTol).Where(e => !Excluded(e.P)).ToList(); var g = Grid(ends);
                        var pairs = new List<(double gap, FreeEnd a, FreeEnd b)>();
                        foreach (var a in ends)
                            foreach (var b in Near(g, a.P))
                            {
                                if (!Compatible(a, b) || !SameSize(a, b) || Dot2(a.Dir, b.Dir) > -0.9995) continue;
                                var w = new XYZ(b.P.X - a.P.X, b.P.Y - a.P.Y, 0);
                                double along = Dot2(w, a.Dir), lat = Math.Abs(Cross2(a.Dir, w));
                                if (lat > lateralTol || along < -maxTrim || along > maxGap) continue;
                                if (a.Id.GetIdValue() > b.Id.GetIdValue()) continue; // 每對只算一次
                                pairs.Add((Math.Abs(along), a, b));
                            }
                        if (pairs.Count == 0) break;
                        var used = new HashSet<ElementId>(); int n0 = 0;
                        foreach (var (gap, a, b) in pairs.OrderBy(x => x.gap))
                        {
                            if (used.Contains(a.Id) || used.Contains(b.Id)) continue;
                            // b 的另一端若已連接則不合併（避免刪掉已接管件的管）
                            var bc = doc.GetElement(b.Id) as MEPCurve; if (bc == null || doc.GetElement(a.Id) == null) continue;
                            var bOtherConn = EndConnectorAt(bc, b.Other);
                            if (bOtherConn != null && bOtherConn.IsConnected) continue;
                            used.Add(a.Id); used.Add(b.Id); Inc(cand, "merge"); n0++;
                            if (sw.Elapsed.TotalSeconds > budget) { incomplete = true; break; }
                            var A = a; var B = b;
                            RunOp("merge", a.P, () =>
                            {
                                var far = new XYZ(B.Other.X, B.Other.Y, A.Z);
                                SetEnd((MEPCurve)doc.GetElement(A.Id), A.Other, far);
                                doc.Delete(B.Id);
                            });
                        }
                        Refresh();
                        if (n0 == 0 || dryRun) break;
                    }
                }

                // ---- 第 1 輪：彎頭與變徑
                if ((doElbow || doTrans) && !incomplete)
                {
                    var ends = FreeEnds(curves, zTol).Where(e => !Excluded(e.P)).ToList(); var g = Grid(ends);
                    var ops = new List<(double score, string kind, FreeEnd a, FreeEnd b, XYZ x)>();
                    foreach (var a in ends)
                        foreach (var b in Near(g, a.P))
                        {
                            if (!Compatible(a, b) || a.Id.GetIdValue() > b.Id.GetIdValue()) continue;
                            double dot = Dot2(a.Dir, b.Dir);
                            if (Math.Abs(dot) < cosPar)
                            {
                                if (!doElbow) continue;
                                if (!Intersect2(a.P, a.Dir, b.P, b.Dir, out double ta, out double tb)) continue;
                                if (ta < -maxTrim || ta > maxGap || tb < -maxTrim || tb > maxGap) continue;
                                // 修剪後不可短於 100 mm
                                if (a.P.DistanceTo(a.Other) + ta < 100 / 304.8 || b.P.DistanceTo(b.Other) + tb < 100 / 304.8) continue;
                                var x = new XYZ(a.P.X + a.Dir.X * ta, a.P.Y + a.Dir.Y * ta, a.Z);
                                ops.Add((Math.Abs(ta) + Math.Abs(tb), "elbow", a, b, x));
                            }
                            else if (dot < -0.9995 && doTrans && !SameSize(a, b))
                            {
                                var w = new XYZ(b.P.X - a.P.X, b.P.Y - a.P.Y, 0);
                                double along = Dot2(w, a.Dir), lat = Math.Abs(Cross2(a.Dir, w));
                                if (lat > lateralTol || along < -maxTrim || along > maxGap) continue;
                                var m = new XYZ((a.P.X + b.P.X) / 2, (a.P.Y + b.P.Y) / 2, a.Z);
                                ops.Add((Math.Abs(along), "transition", a, b, m));
                            }
                        }
                    var usedEnd = new HashSet<string>();
                    string Key(FreeEnd e) => e.Id.GetIdValue() + "@" + Math.Round(e.P.X, 3) + "," + Math.Round(e.P.Y, 3);
                    // 彎頭先做（彎頭需要較長的直段，先佔位），再做變徑
                    foreach (var op in ops.OrderBy(o => o.kind == "elbow" ? 0 : 1).ThenBy(o => o.score))
                    {
                        if (usedEnd.Contains(Key(op.a)) || usedEnd.Contains(Key(op.b))) continue;
                        usedEnd.Add(Key(op.a)); usedEnd.Add(Key(op.b)); Inc(cand, op.kind);
                        if (sw.Elapsed.TotalSeconds > budget) { incomplete = true; break; }
                        var o = op;
                        Action Make(ElementId fallbackElbow) => () =>
                        {
                            var ac = doc.GetElement(o.a.Id) as MEPCurve ?? throw new Exception("管已不存在");
                            var bcv = doc.GetElement(o.b.Id) as MEPCurve ?? throw new Exception("管已不存在");
                            SetEnd(ac, o.a.Other, o.x);
                            SetEnd(bcv, o.b.Other, new XYZ(o.x.X, o.x.Y, o.b.Z));
                            doc.Regenerate();
                            var ca = EndConnectorAt(ac, o.x); var cb = EndConnectorAt(bcv, o.x);
                            if (o.kind != "elbow") { doc.Create.NewTransitionFitting(ca, cb); return; }
                            if (fallbackElbow == null) { doc.Create.NewElbowFitting(ca, cb); return; }
                            // 暫時把備援彎頭排到佈管偏好第一順位，建立後移除（已建立的彎頭保持該族群）
                            var rpm = ((MEPCurveType)doc.GetElement(ac.GetTypeId())).RoutingPreferenceManager;
                            var fs = (FamilySymbol)doc.GetElement(fallbackElbow); if (!fs.IsActive) { fs.Activate(); doc.Regenerate(); }
                            var rule = new RoutingPreferenceRule(fallbackElbow, "fallback"); rule.AddCriterion(PrimarySizeCriterion.All());
                            rpm.AddRule(RoutingPreferenceRuleGroupType.Elbows, rule, 0);
                            try { doc.Create.NewElbowFitting(ca, cb); }
                            finally { rpm.RemoveRule(RoutingPreferenceRuleGroupType.Elbows, 0); }
                        };
                        var tries = new List<Action> { Make(null) };
                        if (o.kind == "elbow") tries.AddRange(elbowFallbacks.Select(Make));
                        RunOp(o.kind, o.x, tries.ToArray());
                    }
                }

                // ---- 第 2 輪：三通
                if (doTee && !incomplete)
                {
                    Refresh();
                    var ends = FreeEnds(curves, zTol).Where(e => !Excluded(e.P)).ToList();
                    // 管身的格點索引
                    var bodies = new Dictionary<(long, long), List<MEPCurve>>();
                    foreach (var c in curves)
                    {
                        var ln = (c.Location as LocationCurve)?.Curve as Line; if (ln == null) continue;
                        XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
                        long x0 = (long)Math.Floor(Math.Min(a.X, b.X) / maxGap), x1 = (long)Math.Floor(Math.Max(a.X, b.X) / maxGap);
                        long y0 = (long)Math.Floor(Math.Min(a.Y, b.Y) / maxGap), y1 = (long)Math.Floor(Math.Max(a.Y, b.Y) / maxGap);
                        for (long i = x0; i <= x1; i++) for (long j = y0; j <= y1; j++)
                            { if (!bodies.TryGetValue((i, j), out var l)) bodies[(i, j)] = l = new List<MEPCurve>(); l.Add(c); }
                    }
                    var ops = new List<(double score, FreeEnd a, ElementId b, XYZ x)>();
                    foreach (var a in ends)
                    {
                        long kx = (long)Math.Floor(a.P.X / maxGap), ky = (long)Math.Floor(a.P.Y / maxGap);
                        var seen = new HashSet<ElementId>();
                        (double score, MEPCurve b, XYZ x)? best = null;
                        for (long dx = -1; dx <= 1; dx++) for (long dy = -1; dy <= 1; dy++)
                        {
                            if (!bodies.TryGetValue((kx + dx, ky + dy), out var l)) continue;
                            foreach (var b in l)
                            {
                                if (b.Id == a.Id || !seen.Add(b.Id) || SysTypeOf(b) != a.Sys) continue;
                                var ln = (Line)((LocationCurve)b.Location).Curve;
                                if (Math.Abs(ln.GetEndPoint(0).Z - a.Z) > zTol) continue;
                                var dB = new XYZ(ln.Direction.X, ln.Direction.Y, 0); if (dB.GetLength() < 1e-6) continue; dB = dB.Normalize();
                                if (Math.Abs(Dot2(a.Dir, dB)) > 0.2) continue; // 須大致垂直
                                if (!Intersect2(a.P, a.Dir, ln.GetEndPoint(0), dB, out double ta, out _)) continue;
                                var (bs1, bs2) = SizeOf(b);
                                if (ta < -Math.Max(bs1, bs2) / 2 - 0.01 || ta > maxGap) continue;
                                var x = new XYZ(a.P.X + a.Dir.X * ta, a.P.Y + a.Dir.Y * ta, ln.GetEndPoint(0).Z);
                                double margin = Math.Max(a.S1, a.S2) / 2 + Math.Max(bs1, bs2) / 2 + 150 / 304.8;
                                if (!OnSegment2(x, ln, margin)) continue;
                                if (best == null || Math.Abs(ta) < best.Value.score) best = (Math.Abs(ta), b, x);
                            }
                        }
                        if (best != null) ops.Add((best.Value.score, a, best.Value.b.Id, best.Value.x));
                    }
                    var children = new Dictionary<ElementId, List<ElementId>>();
                    foreach (var op in ops.OrderBy(o => o.score))
                    {
                        Inc(cand, "tee");
                        if (sw.Elapsed.TotalSeconds > budget) { incomplete = true; break; }
                        var o = op;
                        RunOp("tee", o.x, () =>
                        {
                            var ac = doc.GetElement(o.a.Id) as MEPCurve ?? throw new Exception("支管已不存在");
                            // 找出目前包含交點的主管段（主管可能已被前面的三通打斷）
                            var pool = new List<ElementId> { o.b };
                            if (children.TryGetValue(o.b, out var ch)) pool.AddRange(ch);
                            MEPCurve main = null;
                            foreach (var id in pool)
                            {
                                var m = doc.GetElement(id) as MEPCurve; if (m == null) continue;
                                var ln = (Line)((LocationCurve)m.Location).Curve;
                                if (OnSegment2(o.x, ln, 0.2) && Math.Abs(Math.Abs(Cross2(new XYZ(ln.Direction.X, ln.Direction.Y, 0), new XYZ(o.x.X - ln.GetEndPoint(0).X, o.x.Y - ln.GetEndPoint(0).Y, 0)))) < 0.05) { main = m; break; }
                            }
                            if (main == null) throw new Exception("找不到包含交點的主管段");
                            SetEnd(ac, o.a.Other, new XYZ(o.x.X, o.x.Y, o.a.Z));
                            ElementId newId = isPipe ? PlumbingUtils.BreakCurve(doc, main.Id, o.x) : MechanicalUtils.BreakCurve(doc, main.Id, o.x);
                            doc.Regenerate();
                            var m2 = (MEPCurve)doc.GetElement(newId);
                            var c1 = EndConnectorAt(main, o.x); var c2 = EndConnectorAt(m2, o.x); var cb = EndConnectorAt(ac, o.x);
                            doc.Create.NewTeeFitting(c1, c2, cb);
                            if (!children.TryGetValue(o.b, out var lst)) children[o.b] = lst = new List<ElementId>();
                            lst.Add(newId);
                        });
                    }
                }

                }
                catch (Exception ex) { fatal = ex.Message; incomplete = true; }   // 已完成的操作保留
                if (dryRun) tg.RollBack(); else tg.Assimilate();
            }

            return new
            {
                DryRun = dryRun, Fatal = fatal, Curves = curveIds.Count, Incomplete = incomplete, Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
                Candidates = cand, Done = done, Failed = fail, Errors = errs, FailedPoints = failedPts
            };
        }

        /// <summary>
        /// adopt_mep_sizes：預設管徑的管串採用相鄰標註管的管徑。
        /// { levelName?, systemTypeId?, defaultMarker='預設', maxGapMm=1500, zTolMm=30, dryRun=false }
        /// 種子：預設管（Comments 含 defaultMarker）的自由端與非預設管的自由端共線相對、管徑不同、間距 ≤ maxGap。
        /// 管串：自種子沿「直接相連」或「經 2 個接頭的管件（彎頭）」相連的預設管擴展；遇三通、變徑、非預設管即停。
        /// 每串一個交易（錯誤即回滾該串）。Comments 的 defaultMarker 片段改為「補徑（相鄰標註 DNxx）」。
        /// </summary>
        private object AdoptMepSizes(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string marker = parameters["defaultMarker"]?.Value<string>() ?? "預設";
            double maxGap = (parameters["maxGapMm"]?.Value<double>() ?? 1500) / 304.8;
            double zTol = (parameters["zTolMm"]?.Value<double>() ?? 30) / 304.8;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            var p = new JObject(parameters); p["category"] = "pipe";
            var curves = CollectMepCurves(doc, p, true);
            string Cm(Element e) => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "";
            bool IsDefault(Element e) => Cm(e).Contains(marker);

            var ends = FreeEnds(curves, zTol);
            var seeds = new List<(double gap, ElementId def, double size)>();
            var grid = new Dictionary<(long, long), List<FreeEnd>>();
            foreach (var e in ends) { var k = ((long)Math.Floor(e.P.X / maxGap), (long)Math.Floor(e.P.Y / maxGap)); if (!grid.TryGetValue(k, out var l)) grid[k] = l = new List<FreeEnd>(); l.Add(e); }
            foreach (var a in ends)
            {
                if (!IsDefault(a.C)) continue;
                long kx = (long)Math.Floor(a.P.X / maxGap), ky = (long)Math.Floor(a.P.Y / maxGap);
                for (long dx = -1; dx <= 1; dx++) for (long dy = -1; dy <= 1; dy++)
                {
                    if (!grid.TryGetValue((kx + dx, ky + dy), out var l)) continue;
                    foreach (var b in l)
                    {
                        if (b.Id == a.Id || b.Sys != a.Sys || Math.Abs(a.Z - b.Z) > zTol || IsDefault(b.C) || SameSize(a, b)) continue;
                        if (Dot2(a.Dir, b.Dir) > -0.9995) continue;
                        var w = new XYZ(b.P.X - a.P.X, b.P.Y - a.P.Y, 0);
                        double along = Dot2(w, a.Dir), lat = Math.Abs(Cross2(a.Dir, w));
                        if (lat > 30 / 304.8 || along < -300 / 304.8 || along > maxGap) continue;
                        seeds.Add((Math.Abs(along), a.Id, b.S1));
                    }
                }
            }

            var assigned = new HashSet<ElementId>(); int chains = 0, pipesChanged = 0, failedChains = 0; var errs = new List<string>();
            var changes = new List<object>();
            foreach (var s in seeds.OrderBy(x => x.gap))
            {
                if (assigned.Contains(s.def)) continue;
                // 擴展管串
                var chain = new List<ElementId>(); var q = new Queue<ElementId>(); q.Enqueue(s.def); var seen = new HashSet<ElementId> { s.def };
                while (q.Count > 0)
                {
                    var id = q.Dequeue(); var c = doc.GetElement(id) as Pipe; if (c == null) continue;
                    chain.Add(id);
                    foreach (Connector cn in c.ConnectorManager.Connectors)
                    {
                        if (!cn.IsConnected) continue;
                        foreach (Connector r in cn.AllRefs)
                        {
                            var owner = r.Owner; if (owner == null || owner.Id == id) continue;
                            if (owner is Pipe op2) { if (IsDefault(op2) && seen.Add(op2.Id)) q.Enqueue(op2.Id); continue; }
                            if (owner is FamilyInstance fi && fi.MEPModel?.ConnectorManager != null && fi.MEPModel.ConnectorManager.Connectors.Size == 2
                                && (fi.MEPModel as MechanicalFitting)?.PartType == PartType.Elbow)
                            {
                                foreach (Connector fc in fi.MEPModel.ConnectorManager.Connectors)
                                    foreach (Connector r2 in fc.AllRefs)
                                        if (r2.Owner is Pipe np && np.Id != id && IsDefault(np) && seen.Add(np.Id)) q.Enqueue(np.Id);
                            }
                        }
                    }
                }
                foreach (var id in chain) assigned.Add(id);
                double dnMm = Math.Round(s.size * 304.8);
                chains++;
                changes.Add(new { Seed = s.def.GetIdValue(), Pipes = chain.Count, NewDN = dnMm });
                if (dryRun) { pipesChanged += chain.Count; continue; }
                var pre = new RollbackOnErrorPreprocessor();
                using (var t = new Transaction(doc, "補管徑"))
                {
                    t.Start();
                    var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(pre); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o);
                    string err = null;
                    try
                    {
                        foreach (var id in chain)
                        {
                            var c = (Pipe)doc.GetElement(id);
                            c.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).Set(s.size);
                            var cp = c.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                            string old = cp?.AsString() ?? "";
                            int i = old.IndexOf(marker);
                            string nw = (i >= 0 ? old.Substring(0, i) : old + " ") + "補徑（相鄰標註 DN" + dnMm + "）";
                            nw = System.Text.RegularExpressions.Regex.Replace(nw, @"DN\d+(?= )", "DN" + dnMm, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
                            cp?.Set(nw);
                        }
                    }
                    catch (Exception ex) { err = ex.Message; }
                    if (err != null) t.RollBack();
                    else { var st = t.Commit(); if (st != TransactionStatus.Committed) err = pre.LastError ?? st.ToString(); }
                    if (err == null) pipesChanged += chain.Count;
                    else { failedChains++; if (errs.Count < 10) errs.Add(err); }
                }
            }
            return new { DryRun = dryRun, Pipes = curves.Count, Seeds = seeds.Count, Chains = chains, PipesChanged = pipesChanged, FailedChains = failedChains, Errors = errs,
                         Sample = changes.Take(20).ToList() };
        }

        #endregion
    }
}
