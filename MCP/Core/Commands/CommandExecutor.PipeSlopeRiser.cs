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
    // =====================================================================================
    // slope_pipe_networks / connect_risers（2026-12-01，TN II 給排水建模）
    //
    // slope_pipe_networks：重力排水管網加洩水坡度。
    //   以接頭追蹤「經管件相連」的管網；出口 = 最靠近同系統立管（XY ≤ outletRadiusMm、Z 在立管範圍內）的節點，
    //   否則取最大管徑的自由端。以出口為起點計算各節點累積落差（管長 × 坡度，DN ≤ dnThresholdMm 用 slopeSmall，
    //   其餘 slopeLarge）。最上游點保持原高程（只往下降，不會往上頂到樓板），出口最低。
    //   作法：記錄管網內管件 → 刪除管件 → 依新高程重設各管端點 → 逐一重建管件（各自交易，失敗只回滾該管件）。
    //   整批包在 TransactionGroup（一次 Ctrl+Z）。
    //
    // connect_risers：立管與水平管連接。
    //   1) 立管對齊：同系統、端點相接（dz ≤ 60 mm、XY ≤ stackXYTolMm）的垂直管串成一支立管，XY 統一為中位數。
    //   2) 接點：每個立管端點（兩段相接 = 貫通點、單一端點 = 端點）找同系統水平管自由端（XY ≤ maxGapMm、
    //      |dz| ≤ zTolMm），水平管延伸至立管軸心（側向偏移 ≤ maxSkewMm 時直接斜接到軸心，否則加一段短接管＋彎頭），
    //      立管端點高程改為水平管在軸心處的高程；貫通點建三通（立管為主管），端點建彎頭。
    //   3) 其餘立管段相接處（無水平管）直接以接頭連接（union 或 ConnectTo）。
    // =====================================================================================
    public partial class CommandExecutor
    {
        
        private static bool IsVerticalPipe(Pipe p, out Line ln)
        {
            ln = (p.Location as LocationCurve)?.Curve as Line;
            if (ln == null) return false;
            XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
            return Math.Abs(a.Z - b.Z) > 300 / 304.8 && new XYZ(a.X - b.X, a.Y - b.Y, 0).GetLength() < 50 / 304.8;
        }

        private static bool IsNearHorizontalPipe(Pipe p, out Line ln, double maxSlope = 0.035)
        {
            ln = (p.Location as LocationCurve)?.Curve as Line;
            if (ln == null) return false;
            XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
            double h = new XYZ(a.X - b.X, a.Y - b.Y, 0).GetLength();
            if (h < 1e-6) return false;
            return Math.Abs(a.Z - b.Z) <= Math.Max(30 / 304.8, h * maxSlope);
        }

        private static string CommentOf(Element e) => e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "";

        private static bool IsFitting(Element e) =>
            e is FamilyInstance fi && fi.MEPModel is MechanicalFitting;

        private static Transaction StartRollbackTx(Document doc, string name, RollbackOnErrorPreprocessor pre)
        {
            var t = new Transaction(doc, name); t.Start();
            var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(pre); o.SetClearAfterRollback(true); t.SetFailureHandlingOptions(o);
            return t;
        }

        /// <summary>執行一個獨立交易；錯誤即回滾並回傳錯誤字串（成功回 null）。</summary>
        private static string RunTx(Document doc, string name, Action body)
        {
            var pre = new RollbackOnErrorPreprocessor();
            using (var t = StartRollbackTx(doc, name, pre))
            {
                try { body(); }
                catch (Exception ex) { t.RollBack(); return ex.Message; }
                var st = t.Commit();
                return st == TransactionStatus.Committed ? null : (pre.LastError ?? ("交易狀態 " + st));
            }
        }

        private static List<Pipe> CollectPipesFiltered(Document doc, JObject p)
        {
            var sysIds = (p["systemTypeIds"] as JArray)?.Select(x => x.Value<IdType>()).ToHashSet();
            string cm = p["commentContains"]?.Value<string>();
            string lv = p["levelName"]?.Value<string>();
            return new FilteredElementCollector(doc).OfClass(typeof(Pipe)).Cast<Pipe>()
                .Where(x => sysIds == null || sysIds.Contains(SysTypeOf(x).GetIdValue()))
                .Where(x => string.IsNullOrEmpty(cm) || CommentOf(x).Contains(cm))
                .Where(x => string.IsNullOrEmpty(lv) || x.ReferenceLevel?.Name == lv)
                .ToList();
        }

        private static (Connector c0, Connector c1) EndConnectors(MEPCurve c)
        {
            var ln = (Line)((LocationCurve)c.Location).Curve;
            return (EndConnectorAt(c, ln.GetEndPoint(0)), EndConnectorAt(c, ln.GetEndPoint(1)));
        }

        private static double Dxy(XYZ a, XYZ b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        /// <summary>依記錄的管端（管 Id + 端點序）重建管件：2 端 → 彎頭／變徑／直接相接；3 端 → 三通；4 端 → 四通。</summary>
        private static void RebuildFitting(Document doc, List<(ElementId pipe, int end)> members, XYZ center)
        {
            var cons = new List<(Connector c, XYZ dir)>();
            foreach (var (pid, end) in members)
            {
                var pc = doc.GetElement(pid) as MEPCurve ?? throw new Exception("管已不存在");
                var ln = (Line)((LocationCurve)pc.Location).Curve;
                XYZ here = ln.GetEndPoint(end), far = ln.GetEndPoint(1 - end);
                var cn = EndConnectorAt(pc, here);
                if (cn == null || cn.IsConnected) throw new Exception("管端已連接或找不到接頭");
                cons.Add((cn, (far - here).Normalize()));
            }
            if (cons.Count == 2)
            {
                double dot = cons[0].dir.DotProduct(cons[1].dir);
                if (dot < -0.999)
                {
                    bool same = Math.Abs(cons[0].c.Radius - cons[1].c.Radius) < 0.002;
                    if (!same) { doc.Create.NewTransitionFitting(cons[0].c, cons[1].c); return; }
                    try { doc.Create.NewUnionFitting(cons[0].c, cons[1].c); } catch { cons[0].c.ConnectTo(cons[1].c); }
                    return;
                }
                doc.Create.NewElbowFitting(cons[0].c, cons[1].c);
                return;
            }
            // 主管 = 方向最相反的一對
            int bi = 0, bj = 1; double bd = 2;
            for (int i = 0; i < cons.Count; i++) for (int j = i + 1; j < cons.Count; j++)
                { double d = cons[i].dir.DotProduct(cons[j].dir); if (d < bd) { bd = d; bi = i; bj = j; } }
            var rest = Enumerable.Range(0, cons.Count).Where(k => k != bi && k != bj).ToList();
            if (cons.Count == 3) { doc.Create.NewTeeFitting(cons[bi].c, cons[bj].c, cons[rest[0]].c); return; }
            if (cons.Count == 4) { doc.Create.NewCrossFitting(cons[bi].c, cons[bj].c, cons[rest[0]].c, cons[rest[1]].c); return; }
            throw new Exception("不支援的接頭數 " + cons.Count);
        }

        /// <summary>
        /// slope_pipe_networks：{ systemTypeIds[], commentContains?, levelName?, slopeSmall=0.02, slopeLarge=0.01, dnThresholdMm=75,
        ///   outletRadiusMm=1500, linkGapMm=300, linkZTolMm=300, dryRun=false, timeBudgetSec=280, skipSloped=true }
        /// 管網 = 管件相連 ＋ 幾何相鄰（自由端彼此距離 ≤ linkGapMm，或自由端落在另一管管身上）。
        /// 出口：管網內每支同系統立管（XY ≤ outletRadiusMm、Z 範圍涵蓋）最近的節點都是出口（多源）；無立管時取最大管徑自由端。
        /// </summary>
        private object SlopePipeNetworks(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            double sSmall = parameters["slopeSmall"]?.Value<double>() ?? 0.02;
            double sLarge = parameters["slopeLarge"]?.Value<double>() ?? 0.01;
            double dnTh = (parameters["dnThresholdMm"]?.Value<double>() ?? 75) / 304.8 + 1e-4;
            double outletR = (parameters["outletRadiusMm"]?.Value<double>() ?? 1500) / 304.8;
            double gap = (parameters["linkGapMm"]?.Value<double>() ?? 300) / 304.8;
            double gz = (parameters["linkZTolMm"]?.Value<double>() ?? 300) / 304.8;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool skipSloped = parameters["skipSloped"]?.Value<bool>() ?? true;
            double budget = parameters["timeBudgetSec"]?.Value<double>() ?? 280;
            var sw = Stopwatch.StartNew();

            var all = CollectPipesFiltered(doc, parameters);
            var P = new List<(Pipe p, Line l, ElementId sys, double dn, double s)>();
            var risers = new List<(ElementId sys, XYZ xy, double z0, double z1)>();
            foreach (var p in all)
            {
                if (IsVerticalPipe(p, out var vl))
                    risers.Add((SysTypeOf(p), vl.GetEndPoint(0), Math.Min(vl.GetEndPoint(0).Z, vl.GetEndPoint(1).Z), Math.Max(vl.GetEndPoint(0).Z, vl.GetEndPoint(1).Z)));
                else if (IsNearHorizontalPipe(p, out var hl))
                {
                    double dn = p.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).AsDouble();
                    P.Add((p, hl, SysTypeOf(p), dn, dn <= dnTh ? sSmall : sLarge));
                }
            }
            var sysSet = P.Select(x => x.sys).ToHashSet();
            foreach (var p in new FilteredElementCollector(doc).OfClass(typeof(Pipe)).Cast<Pipe>())
                if (sysSet.Contains(SysTypeOf(p)) && IsVerticalPipe(p, out var vl2) && !risers.Any(r => r.xy.IsAlmostEqualTo(vl2.GetEndPoint(0))))
                    risers.Add((SysTypeOf(p), vl2.GetEndPoint(0), Math.Min(vl2.GetEndPoint(0).Z, vl2.GetEndPoint(1).Z), Math.Max(vl2.GetEndPoint(0).Z, vl2.GetEndPoint(1).Z)));
            var pIndex = P.Select((x, i) => (x.p.Id, i)).ToDictionary(t => t.Id, t => t.i);

            // ---------- 節點 ----------
            var nodeXY = new Dictionary<string, XYZ>(); var nodeSys = new Dictionary<string, ElementId>();
            var nodeOf = new Dictionary<(int, int), string>();
            var fittingMembers = new Dictionary<ElementId, List<(ElementId, int)>>();
            var freeEnds = new List<(int i, int end, XYZ pt)>();
            for (int i = 0; i < P.Count; i++)
                for (int end = 0; end < 2; end++)
                {
                    XYZ pt = P[i].l.GetEndPoint(end); var cn = EndConnectorAt(P[i].p, pt); string node = null;
                    if (cn != null && cn.IsConnected)
                        foreach (Connector r in cn.AllRefs)
                        {
                            var ow = r.Owner; if (ow == null || ow.Id == P[i].p.Id) continue;
                            if (IsFitting(ow))
                            {
                                node = "F" + ow.Id.GetIdValue(); nodeXY[node] = (ow.Location as LocationPoint)?.Point ?? pt;
                                if (!fittingMembers.TryGetValue(ow.Id, out var mem)) fittingMembers[ow.Id] = mem = new List<(ElementId, int)>();
                                if (!mem.Contains((P[i].p.Id, end))) mem.Add((P[i].p.Id, end));
                            }
                            else if (ow is Pipe) { node = "C" + Math.Round(pt.X, 2) + "," + Math.Round(pt.Y, 2) + "," + Math.Round(pt.Z, 1); nodeXY[node] = pt; }
                        }
                    if (node != null) { nodeOf[(i, end)] = node; nodeSys[node] = P[i].sys; }
                    else freeEnds.Add((i, end, pt));
                }
            // 管件若接到集合外的管（例如其他系統），整個管件不刪不重建：其上的管端視為固定節點
            var fixedFittings = new HashSet<ElementId>();
            foreach (var kv in fittingMembers)
            {
                var fi = (FamilyInstance)doc.GetElement(kv.Key);
                foreach (Connector fc in fi.MEPModel.ConnectorManager.Connectors)
                    if (fc.IsConnected) foreach (Connector r in fc.AllRefs)
                            if (r.Owner is Pipe op && op.Id != fi.Id && !pIndex.ContainsKey(op.Id)) fixedFittings.Add(kv.Key);
            }
            // 自由端分群（彼此 ≤ gap）或併入既有節點
            int[] par = Enumerable.Range(0, freeEnds.Count).ToArray();
            int Find(int x) { while (par[x] != x) x = par[x] = par[par[x]]; return x; }
            var fnodes = nodeXY.Keys.ToList();
            var joinNode = new string[freeEnds.Count];
            for (int a = 0; a < freeEnds.Count; a++)
            {
                var A = freeEnds[a];
                foreach (var n in fnodes)
                    if (nodeSys[n] == P[A.i].sys && Dxy(nodeXY[n], A.pt) <= gap && Math.Abs(nodeXY[n].Z - A.pt.Z) <= gz && !n.EndsWith("#" + A.i)) { joinNode[a] = n; break; }
                if (joinNode[a] != null) continue;
                for (int b = a + 1; b < freeEnds.Count; b++)
                {
                    var B = freeEnds[b];
                    if (B.i == A.i || P[B.i].sys != P[A.i].sys) continue;
                    if (Dxy(A.pt, B.pt) <= gap && Math.Abs(A.pt.Z - B.pt.Z) <= gz) par[Find(a)] = Find(b);
                }
            }
            var clusters = Enumerable.Range(0, freeEnds.Count).Where(a => joinNode[a] == null).GroupBy(Find).ToList();
            var tAttach = new List<(int end, int body, double u, XYZ proj)>();   // 自由端 → 管身
            var internalNodes = new Dictionary<int, List<(double u, string node)>>();
            int kc = 0;
            foreach (var g in clusters)
            {
                var mem = g.ToList();
                if (mem.Count == 1)
                {
                    // 落在其他管身上 → 管身內部節點
                    var A = freeEnds[mem[0]]; (double d, int body, double u, XYZ proj)? best = null;
                    for (int j = 0; j < P.Count; j++)
                    {
                        if (j == A.i || P[j].sys != P[A.i].sys) continue;
                        XYZ a0 = P[j].l.GetEndPoint(0), a1 = P[j].l.GetEndPoint(1);
                        var ab = new XYZ(a1.X - a0.X, a1.Y - a0.Y, 0); double L = ab.GetLength(); if (L < 1e-6) continue;
                        double u = Dot2(new XYZ(A.pt.X - a0.X, A.pt.Y - a0.Y, 0), ab) / L;
                        if (u < 0.15 || u > L - 0.15) continue;
                        double lat = Math.Abs(Cross2(ab / L, new XYZ(A.pt.X - a0.X, A.pt.Y - a0.Y, 0)));
                        double zb = a0.Z + (a1.Z - a0.Z) * u / L;
                        if (lat > gap || Math.Abs(zb - A.pt.Z) > gz) continue;
                        if (best == null || lat < best.Value.d) best = (lat, j, u / L, new XYZ(a0.X + ab.X * u / L, a0.Y + ab.Y * u / L, zb));
                    }
                    if (best != null)
                    {
                        string node = "I" + best.Value.body + "_" + Math.Round(best.Value.u, 4);
                        nodeXY[node] = best.Value.proj; nodeSys[node] = P[A.i].sys;
                        if (!internalNodes.TryGetValue(best.Value.body, out var lst)) internalNodes[best.Value.body] = lst = new List<(double, string)>();
                        lst.Add((best.Value.u, node)); nodeOf[(A.i, A.end)] = node;
                        tAttach.Add((mem[0], best.Value.body, best.Value.u, best.Value.proj));
                        continue;
                    }
                }
                string key = (mem.Count == 1 ? "E" : "K") + (kc++);
                var cx = mem.Average(m => freeEnds[m].pt.X); var cy = mem.Average(m => freeEnds[m].pt.Y); var cz = mem.Average(m => freeEnds[m].pt.Z);
                nodeXY[key] = new XYZ(cx, cy, cz); nodeSys[key] = P[freeEnds[mem[0]].i].sys;
                foreach (var m in mem) nodeOf[(freeEnds[m].i, freeEnds[m].end)] = key;
            }
            for (int a = 0; a < freeEnds.Count; a++) if (joinNode[a] != null) nodeOf[(freeEnds[a].i, freeEnds[a].end)] = joinNode[a];

            // ---------- 邊 ----------
            var adj = new Dictionary<string, List<(string to, double w, int pipe)>>();
            void AddEdge(string a, string b, double w, int pi)
            {
                if (a == b) return;
                if (!adj.TryGetValue(a, out var la)) adj[a] = la = new List<(string, double, int)>(); la.Add((b, w, pi));
                if (!adj.TryGetValue(b, out var lb)) adj[b] = lb = new List<(string, double, int)>(); lb.Add((a, w, pi));
            }
            for (int i = 0; i < P.Count; i++)
            {
                var seq = new List<string> { nodeOf[(i, 0)] };
                if (internalNodes.TryGetValue(i, out var inn)) seq.AddRange(inn.OrderBy(x => x.u).Select(x => x.node));
                seq.Add(nodeOf[(i, 1)]);
                for (int k = 0; k + 1 < seq.Count; k++) AddEdge(seq[k], seq[k + 1], Dxy(nodeXY[seq[k]], nodeXY[seq[k + 1]]) * P[i].s, i);
                foreach (var n in seq) if (!adj.ContainsKey(n)) adj[n] = new List<(string, double, int)>();
            }
            // ---------- 分量 ----------
            var comp = new Dictionary<string, int>(); int nc = 0;
            foreach (var n0 in adj.Keys)
            {
                if (comp.ContainsKey(n0)) continue;
                var st = new Stack<string>(); st.Push(n0); comp[n0] = nc;
                while (st.Count > 0) { var n = st.Pop(); foreach (var e in adj[n]) if (!comp.ContainsKey(e.to)) { comp[e.to] = nc; st.Push(e.to); } }
                nc++;
            }
            var compPipes = new Dictionary<int, List<int>>();
            for (int i = 0; i < P.Count; i++) { int c = comp[nodeOf[(i, 0)]]; if (!compPipes.TryGetValue(c, out var l)) compPipes[c] = l = new List<int>(); l.Add(i); }

            int netsDone = 0, netsSkipped = 0, netsFailed = 0, pipesSloped = 0, fitOk = 0, fitFail = 0, outletRiser = 0, outletFree = 0;
            double maxDropMm = 0; bool incomplete = false; string fatal = null;
            var errs = new List<string>(); var failedPts = new List<double[]>(); var samples = new List<object>();
            var dropHist = new Dictionary<string, int>();

            using (var tg = new TransactionGroup(doc, "給排水洩水坡度"))
            {
                tg.Start();
                try
                {
                    foreach (var kvc in compPipes.OrderByDescending(k => k.Value.Count))
                    {
                        if (sw.Elapsed.TotalSeconds > budget) { incomplete = true; break; }
                        var pis = kvc.Value; var nodes = adj.Keys.Where(n => comp[n] == kvc.Key).ToList();
                        if (skipSloped && pis.All(i => Math.Abs(P[i].l.GetEndPoint(0).Z - P[i].l.GetEndPoint(1).Z) > 5 / 304.8 || P[i].l.Length < 0.3)
                            && pis.Any(i => Math.Abs(P[i].l.GetEndPoint(0).Z - P[i].l.GetEndPoint(1).Z) > 5 / 304.8)) { netsSkipped++; continue; }
                        // 固定管件存在時跳過（避免拉斷與集合外的連接）
                        var compFits = fittingMembers.Keys.Where(f => comp.TryGetValue("F" + f.GetIdValue(), out var c) && c == kvc.Key).ToList();
                        if (compFits.Any(fixedFittings.Contains)) { netsSkipped++; continue; }
                        double zTop = pis.Max(i => Math.Max(P[i].l.GetEndPoint(0).Z, P[i].l.GetEndPoint(1).Z));
                        var sys = P[pis[0]].sys;
                        // 多源出口
                        var sources = new HashSet<string>();
                        foreach (var r in risers.Where(r => r.sys == sys && zTop >= r.z0 - 4.0 && zTop <= r.z1 + 4.0))
                        {
                            string bn = null; double bd = outletR;
                            foreach (var n in nodes) { double d = Dxy(nodeXY[n], r.xy); if (d <= bd) { bd = d; bn = n; } }
                            if (bn != null) sources.Add(bn);
                        }
                        if (sources.Count > 0) outletRiser++;
                        else
                        {
                            outletFree++;
                            var fe = nodes.Where(n => n.StartsWith("E")).ToList(); if (fe.Count == 0) fe = nodes;
                            sources.Add(fe.OrderByDescending(n => adj[n].Count == 0 ? 0 : adj[n].Max(e => P[e.pipe].dn)).ThenBy(n => nodeXY[n].Z).First());
                        }
                        var D = new Dictionary<string, double>(); var pq = new SortedSet<(double, string)>();
                        foreach (var s in sources) { D[s] = 0; pq.Add((0, s)); }
                        while (pq.Count > 0)
                        {
                            var (d, n) = pq.Min; pq.Remove(pq.Min);
                            if (d > D[n] + 1e-9) continue;
                            foreach (var e in adj[n])
                            {
                                double nd = d + e.w;
                                if (!D.TryGetValue(e.to, out var old) || nd < old - 1e-9) { if (D.ContainsKey(e.to)) pq.Remove((old, e.to)); D[e.to] = nd; pq.Add((nd, e.to)); }
                            }
                        }
                        double dmax = D.Values.Max(); double zOut = zTop - dmax;
                        maxDropMm = Math.Max(maxDropMm, dmax * 304.8);
                        string hb = dmax * 304.8 < 50 ? "<50" : dmax * 304.8 < 200 ? "50-200" : dmax * 304.8 < 400 ? "200-400" : dmax * 304.8 < 600 ? "400-600" : ">=600";
                        dropHist[hb] = dropHist.TryGetValue(hb, out var hv) ? hv + 1 : 1;
                        if (dmax < 1e-6) { netsSkipped++; continue; }
                        if (samples.Count < 25) samples.Add(new { Pipes = pis.Count, Fittings = compFits.Count, Sources = sources.Count, Outlet = outletRiser > 0 && sources.Any() ? "riser/free" : "free", DropMm = Math.Round(dmax * 304.8), ZTopMm = Math.Round(zTop * 304.8), Level = P[pis[0]].p.ReferenceLevel?.Name });
                        if (dryRun) { netsDone++; pipesSloped += pis.Count; continue; }

                        // 新端點
                        double ZAt(int i, int end)
                        {
                            string n = nodeOf[(i, end)];
                            string nxt;
                            if (internalNodes.TryGetValue(i, out var inn) && inn.Count > 0)
                            { var o = inn.OrderBy(x => x.u).ToList(); nxt = end == 0 ? o.First().node : o.Last().node; }
                            else nxt = nodeOf[(i, 1 - end)];
                            double dn = D.TryGetValue(n, out var v1) ? v1 : 0, dx = D.TryGetValue(nxt, out var v2) ? v2 : dn;
                            double dd = Dxy(P[i].l.GetEndPoint(end), nodeXY[n]);
                            return zOut + dn + (dn <= dx ? dd : -dd) * P[i].s;
                        }
                        var newLine = new Dictionary<int, (XYZ a, XYZ b)>();
                        foreach (var i in pis)
                        {
                            XYZ a = P[i].l.GetEndPoint(0), b = P[i].l.GetEndPoint(1);
                            newLine[i] = (new XYZ(a.X, a.Y, ZAt(i, 0)), new XYZ(b.X, b.Y, ZAt(i, 1)));
                        }
                        // 搭在管身上的自由端：高程改為管身新線在投影點的高程
                        foreach (var ta in tAttach)
                        {
                            var fe = freeEnds[ta.end]; if (!newLine.ContainsKey(fe.i) || !newLine.ContainsKey(ta.body)) continue;
                            var bl = newLine[ta.body]; double zb = bl.a.Z + (bl.b.Z - bl.a.Z) * ta.u;
                            var nl = newLine[fe.i];
                            newLine[fe.i] = fe.end == 0 ? (new XYZ(nl.a.X, nl.a.Y, zb), nl.b) : (nl.a, new XYZ(nl.b.X, nl.b.Y, zb));
                        }
                        string err = RunTx(doc, "坡度-改管", () =>
                        {
                            if (compFits.Count > 0) doc.Delete(compFits);
                            foreach (var kv in newLine)
                                if (kv.Value.a.DistanceTo(kv.Value.b) > 0.05)
                                    ((LocationCurve)P[kv.Key].p.Location).Curve = Line.CreateBound(kv.Value.a, kv.Value.b);
                        });
                        if (err != null)
                        {
                            netsFailed++; if (errs.Count < 15) errs.Add("net: " + err);
                            var xy = nodeXY[sources.First()]; failedPts.Add(new[] { Math.Round(xy.X * 304.8), Math.Round(xy.Y * 304.8) });
                            continue;
                        }
                        netsDone++; pipesSloped += pis.Count;
                        foreach (var f in compFits)
                        {
                            var mem = fittingMembers[f]; var c = nodeXY["F" + f.GetIdValue()];
                            string fe2 = RunTx(doc, "坡度-管件", () => RebuildFitting(doc, mem, c));
                            if (fe2 == null) fitOk++;
                            else { fitFail++; if (errs.Count < 15) errs.Add("fitting: " + fe2); failedPts.Add(new[] { Math.Round(c.X * 304.8), Math.Round(c.Y * 304.8) }); }
                        }
                    }
                }
                catch (Exception ex) { fatal = ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault(); incomplete = true; }
                if (dryRun) tg.RollBack(); else tg.Assimilate();
            }
            return new
            {
                DryRun = dryRun, Fatal = fatal, Incomplete = incomplete, Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
                HorizontalPipes = P.Count, Risers = risers.Count, Networks = compPipes.Count, NetworksSloped = netsDone, NetworksSkipped = netsSkipped,
                NetworksFailed = netsFailed, PipesSloped = pipesSloped, OutletAtRiser = outletRiser, OutletAtFreeEnd = outletFree,
                MaxDropMm = Math.Round(maxDropMm), DropHistogram = dropHist, VirtualJoints = clusters.Count(g => g.Count() > 1), TeeAttach = tAttach.Count,
                FittingsRebuilt = fitOk, FittingsFailed = fitFail, Errors = errs, FailedPoints = failedPts, Samples = samples
            };
        }

        /// <summary>
        /// connect_risers：{ systemTypeIds[], commentContains?, maxGapMm=1500, zTolMm=1200, stackXYTolMm=600, maxSkewMm=150,
        ///   alignStacks=true, joinRiserSegments=true, dryRun=false, timeBudgetSec=280 }
        /// </summary>
        private object ConnectRisers(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            double maxGap = (parameters["maxGapMm"]?.Value<double>() ?? 1500) / 304.8;
            double zTol = (parameters["zTolMm"]?.Value<double>() ?? 1200) / 304.8;
            double stackTol = (parameters["stackXYTolMm"]?.Value<double>() ?? 600) / 304.8;
            double maxSkew = (parameters["maxSkewMm"]?.Value<double>() ?? 150) / 304.8;
            bool align = parameters["alignStacks"]?.Value<bool>() ?? true;
            bool joinSeg = parameters["joinRiserSegments"]?.Value<bool>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            double budget = parameters["timeBudgetSec"]?.Value<double>() ?? 280;
            var sw = Stopwatch.StartNew();

            var all = CollectPipesFiltered(doc, parameters);
            var vert = all.Where(p => IsVerticalPipe(p, out _)).ToList();
            var horizIds = all.Where(p => !IsVerticalPipe(p, out _) && IsNearHorizontalPipe(p, out _)).Select(p => p.Id).ToList();
            var done = new Dictionary<string, int>(); var fail = new Dictionary<string, int>();
            void Inc(Dictionary<string, int> d, string k) { d[k] = d.TryGetValue(k, out var v) ? v + 1 : 1; }
            var errs = new List<string>(); var failedPts = new List<double[]>();
            bool incomplete = false; string fatal = null; int stacksAligned = 0, stacks = 0, junctions = 0;

            // ---- 立管串接（union-find）
            var idx = vert.Select((p, i) => (p, i)).ToDictionary(t => t.p.Id, t => t.i);
            int[] par = Enumerable.Range(0, vert.Count).ToArray();
            int Find(int x) { while (par[x] != x) x = par[x] = par[par[x]]; return x; }
            var ends = new List<(int i, int end, XYZ p, ElementId sys)>();
            for (int i = 0; i < vert.Count; i++)
            {
                var l = (Line)((LocationCurve)vert[i].Location).Curve;
                ends.Add((i, 0, l.GetEndPoint(0), SysTypeOf(vert[i]))); ends.Add((i, 1, l.GetEndPoint(1), SysTypeOf(vert[i])));
            }
            for (int a = 0; a < ends.Count; a++) for (int b = a + 1; b < ends.Count; b++)
                {
                    var A = ends[a]; var B = ends[b];
                    if (A.i == B.i || A.sys != B.sys) continue;
                    if (Math.Abs(A.p.Z - B.p.Z) <= 60 / 304.8 && Dxy(A.p, B.p) <= stackTol) par[Find(A.i)] = Find(B.i);
                }
            var groups = Enumerable.Range(0, vert.Count).GroupBy(Find).Select(g => g.ToList()).ToList();
            stacks = groups.Count;

            using (var tg = new TransactionGroup(doc, "立管連接"))
            {
                tg.Start();
                try
                {
                    // ---- 1) 對齊
                    if (align)
                    {
                        string err = RunTx(doc, "立管對齊", () =>
                        {
                            foreach (var g in groups)
                            {
                                if (g.Count < 2) continue;
                                var xs = g.Select(i => ((Line)((LocationCurve)vert[i].Location).Curve).GetEndPoint(0)).ToList();
                                double mx = xs.Select(x => x.X).OrderBy(v => v).ElementAt(xs.Count / 2), my = xs.Select(x => x.Y).OrderBy(v => v).ElementAt(xs.Count / 2);
                                bool moved = false;
                                foreach (int i in g)
                                {
                                    var lc = (LocationCurve)vert[i].Location; var l = (Line)lc.Curve;
                                    XYZ a = l.GetEndPoint(0), b = l.GetEndPoint(1);
                                    if (Math.Abs(a.X - mx) < 1e-4 && Math.Abs(a.Y - my) < 1e-4) continue;
                                    lc.Curve = Line.CreateBound(new XYZ(mx, my, a.Z), new XYZ(mx, my, b.Z)); moved = true;
                                }
                                if (moved) stacksAligned++;
                            }
                        });
                        if (err != null) errs.Add("align: " + err);
                    }

                    // ---- 2) 接點清單：同一支立管中，相同高程（≤ 60 mm）的端點合為一個接點
                    var junc = new List<(ElementId sys, XYZ p, List<(ElementId pipe, int end)> mem)>();
                    foreach (var g in groups)
                    {
                        var es = new List<(ElementId, int, XYZ)>();
                        foreach (int i in g)
                        {
                            var l = (Line)((LocationCurve)vert[i].Location).Curve;
                            for (int e = 0; e < 2; e++)
                            {
                                var cn = EndConnectorAt(vert[i], l.GetEndPoint(e));
                                if (cn != null && !cn.IsConnected) es.Add((vert[i].Id, e, l.GetEndPoint(e)));
                            }
                        }
                        foreach (var e in es.OrderBy(t => t.Item3.Z))
                        {
                            var hit = junc.FindIndex(j => j.mem.Count < 2 && j.sys == SysTypeOf(vert[idx[e.Item1]]) && Math.Abs(j.p.Z - e.Item3.Z) <= 60 / 304.8 && Dxy(j.p, e.Item3) < 0.05 && !j.mem.Any(m => m.pipe == e.Item1));
                            if (hit >= 0) junc[hit].mem.Add((e.Item1, e.Item2));
                            else junc.Add((SysTypeOf(vert[idx[e.Item1]]), e.Item3, new List<(ElementId, int)> { (e.Item1, e.Item2) }));
                        }
                    }
                    junctions = junc.Count;

                    // ---- 3) 每個接點找水平管
                    var usedH = new HashSet<string>();
                    var hcache = horizIds.Select(id => (Pipe)doc.GetElement(id)).Select(h => { var l0 = (Line)((LocationCurve)h.Location).Curve; return (id: h.Id, sys: SysTypeOf(h), p0: l0.GetEndPoint(0), p1: l0.GetEndPoint(1)); }).ToList();
                    foreach (var j in junc.OrderBy(j => j.p.Z))
                    {
                        if (sw.Elapsed.TotalSeconds > budget) { incomplete = true; break; }
                        // 候選：同系統水平管的自由端
                        (double score, ElementId h, int end, XYZ q, double lat)? best = null;
                        foreach (var hcv in hcache)
                        {
                            if (hcv.sys != j.sys) continue;
                            if (Dxy(hcv.p0, j.p) > maxGap + 3 && Dxy(hcv.p1, j.p) > maxGap + 3) continue;
                            var hid = hcv.id;
                            var h = doc.GetElement(hid) as Pipe; if (h == null) continue;
                            var l = (Line)((LocationCurve)h.Location).Curve;
                            for (int e = 0; e < 2; e++)
                            {
                                XYZ pt = l.GetEndPoint(e), other = l.GetEndPoint(1 - e);
                                if (Dxy(pt, j.p) > maxGap) continue;
                                var cn = EndConnectorAt(h, pt); if (cn == null || cn.IsConnected) continue;
                                if (usedH.Contains(hid.GetIdValue() + "_" + e)) continue;
                                var dir3 = (pt - other).Normalize(); var dirXY = new XYZ(dir3.X, dir3.Y, 0);
                                if (dirXY.GetLength() < 1e-6) continue;
                                double hl = dirXY.GetLength(); dirXY = dirXY / hl;
                                var w = new XYZ(j.p.X - pt.X, j.p.Y - pt.Y, 0);
                                double t = Dot2(w, dirXY), lat = Math.Abs(Cross2(dirXY, w));
                                if (t < -maxGap * 0.5 || t > maxGap) continue;
                                double zq = pt.Z + dir3.Z / hl * t;   // 沿坡度延伸到軸心處
                                if (Math.Abs(zq - j.p.Z) > zTol) continue;
                                double score = Math.Abs(t) + lat * 2 + Math.Abs(zq - j.p.Z) * 0.5;
                                if (best == null || score < best.Value.score) best = (score, hid, e, new XYZ(pt.X + dirXY.X * t, pt.Y + dirXY.Y * t, zq), lat);
                            }
                        }
                        if (best == null) { if (j.mem.Count == 1) Inc(fail, "no_horizontal_end"); continue; }
                        var bb = best.Value; var J = j;
                        usedH.Add(bb.h.GetIdValue() + "_" + bb.end);
                        if (dryRun) { Inc(done, J.mem.Count == 2 ? "tee" : "elbow"); continue; }
                        string kind = J.mem.Count == 2 ? "tee" : "elbow";
                        string ferr = RunTx(doc, "立管接點", () =>
                        {
                            var h = (Pipe)doc.GetElement(bb.h); var lc = (LocationCurve)h.Location; var l = (Line)lc.Curve;
                            XYZ keep = l.GetEndPoint(1 - bb.end);
                            double zJ = bb.q.Z;
                            XYZ axis = new XYZ(J.p.X, J.p.Y, zJ);
                            Connector hc;
                            if (bb.lat <= maxSkew || bb.lat <= 0.15 * keep.DistanceTo(axis))
                            {
                                // 直接斜接到立管軸心
                                lc.Curve = bb.end == 1 ? Line.CreateBound(keep, axis) : Line.CreateBound(axis, keep);
                                doc.Regenerate(); hc = EndConnectorAt(h, axis);
                            }
                            else
                            {
                                // 延伸到最近點 Q，再加一段短接管 Q→軸心，Q 處加彎頭
                                lc.Curve = bb.end == 1 ? Line.CreateBound(keep, bb.q) : Line.CreateBound(bb.q, keep);
                                var np = Pipe.Create(doc, SysTypeOf(h), h.GetTypeId(), h.ReferenceLevel.Id, bb.q, axis);
                                np.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).Set(h.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).AsDouble());
                                np.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("TNII-P|立管短接管");
                                doc.Regenerate();
                                doc.Create.NewElbowFitting(EndConnectorAt(h, bb.q), EndConnectorAt(np, bb.q));
                                hc = EndConnectorAt(np, axis);
                            }
                            // 立管端點移到 zJ
                            var rcs = new List<Connector>();
                            foreach (var (pid, end) in J.mem)
                            {
                                var r = (Pipe)doc.GetElement(pid); var rlc = (LocationCurve)r.Location; var rl = (Line)rlc.Curve;
                                XYZ a = rl.GetEndPoint(0), b = rl.GetEndPoint(1);
                                if (end == 0) a = new XYZ(a.X, a.Y, zJ); else b = new XYZ(b.X, b.Y, zJ);
                                if (Math.Abs(a.Z - b.Z) < 100 / 304.8) throw new Exception("立管段過短");
                                rlc.Curve = Line.CreateBound(a, b);
                            }
                            doc.Regenerate();
                            foreach (var (pid, end) in J.mem) { var r = (Pipe)doc.GetElement(pid); rcs.Add(EndConnectorAt(r, axis)); }
                            if (rcs.Count == 2) doc.Create.NewTeeFitting(rcs[0], rcs[1], hc);
                            else doc.Create.NewElbowFitting(rcs[0], hc);
                        });
                        if (ferr == null) Inc(done, kind);
                        else
                        {
                            Inc(fail, kind); if (errs.Count < 20) errs.Add(kind + ": " + ferr);
                            failedPts.Add(new[] { Math.Round(J.p.X * 304.8), Math.Round(J.p.Y * 304.8), Math.Round(J.p.Z * 304.8) });
                        }
                    }

                    // ---- 4) 剩餘立管段相接處：直接連接
                    if (joinSeg && !dryRun && !incomplete)
                    {
                        foreach (var j in junc.Where(x => x.mem.Count == 2))
                        {
                            var c0p = doc.GetElement(j.mem[0].pipe) as Pipe; var c1p = doc.GetElement(j.mem[1].pipe) as Pipe;
                            if (c0p == null || c1p == null) continue;
                            var l0 = (Line)((LocationCurve)c0p.Location).Curve; var l1 = (Line)((LocationCurve)c1p.Location).Curve;
                            var cA = EndConnectorAt(c0p, l0.GetEndPoint(j.mem[0].end)); var cB = EndConnectorAt(c1p, l1.GetEndPoint(j.mem[1].end));
                            if (cA == null || cB == null || cA.IsConnected || cB.IsConnected) continue;
                            var mem = j.mem; var at = j.p;
                            string e1 = RunTx(doc, "立管段連接", () =>
                            {
                                // 先讓兩端點完全重合
                                var r1 = (Pipe)doc.GetElement(mem[1].pipe); var lc1 = (LocationCurve)r1.Location; var ll = (Line)lc1.Curve;
                                XYZ target = ((Line)((LocationCurve)doc.GetElement(mem[0].pipe).Location).Curve).GetEndPoint(mem[0].end);
                                XYZ a = ll.GetEndPoint(0), b = ll.GetEndPoint(1);
                                if (mem[1].end == 0) a = target; else b = target;
                                lc1.Curve = Line.CreateBound(a, b); doc.Regenerate();
                                RebuildFitting(doc, mem, target);
                            });
                            if (e1 == null) Inc(done, "riser_join"); else { Inc(fail, "riser_join"); if (errs.Count < 20) errs.Add("riser_join: " + e1); }
                        }
                    }
                }
                catch (Exception ex) { fatal = ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault(); incomplete = true; }
                if (dryRun) tg.RollBack(); else tg.Assimilate();
            }
            return new
            {
                DryRun = dryRun, Fatal = fatal, Incomplete = incomplete, Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
                VerticalPipes = vert.Count, HorizontalPipes = horizIds.Count, Stacks = stacks, StacksAligned = stacksAligned, Junctions = junctions,
                Done = done, Failed = fail, Errors = errs, FailedPoints = failedPts
            };
        }
    }
}
