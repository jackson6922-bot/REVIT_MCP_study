using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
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
    // place_on_level_plane / connect_fixtures（2026-12-01，TN II 給排水建模）
    //
    // place_on_level_plane：工作平面式族群（多數 3D 落水頭、壁掛小便斗）以樓層參考面放置，
    //   NewFamilyInstance(level.GetPlaneReference(), point, refDir, symbol)，再設定「自主體偏移」= z - 樓層高程。
    //   （place_family_instances 對這類族群會落在世界 Z = 0，且偏移唯讀。）
    //
    // connect_fixtures：器具未連接的管接頭 → 最近的合適水平管。
    //   規則 rules[{ familyContains, pipeSystemType: Sanitary|DomesticColdWater|DomesticHotWater, targetSystemTypeIds[] }]
    //   排水接頭找下方管（connector z − maxDropMm ～ −100 mm），給水接頭找上方管（+100 mm ～ +maxRiseMm）。
    //   主管投影點須在管身內（離端點 ≥ 半徑 + 支管徑 + 100 mm）。路徑：接頭方向為水平時先出一段短管 →
    //   垂直管 → 水平支管（排水 2% 往主管下降）→ 打斷主管加三通；側向距離 < 30 mm 時垂直管直接三通接入。
    //   每個接頭各自一個交易，失敗只回滾該接頭。
    // =====================================================================================
    public partial class CommandExecutor
    {
        private object PlaceOnLevelPlane(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var items = parameters["items"] as JArray ?? throw new Exception("請提供 items");
            var results = new List<object>(); int ok = 0;
            using (var t = new Transaction(doc, "以樓層參考面放置族群"))
            {
                t.Start();
                var o = t.GetFailureHandlingOptions(); o.SetFailuresPreprocessor(new MepBatchFailurePreprocessor()); t.SetFailureHandlingOptions(o);
                var lvCache = new Dictionary<string, Level>();
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    try
                    {
                        var sym = doc.GetElement(it["typeId"].Value<IdType>().ToElementId()) as FamilySymbol ?? throw new Exception("typeId 不是族群類型");
                        if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                        string ln = it["levelName"].Value<string>();
                        if (!lvCache.TryGetValue(ln, out var lv)) lvCache[ln] = lv = FindLevelExact(doc, ln) ?? throw new Exception("找不到樓層 " + ln);
                        double x = it["x"].Value<double>() / 304.8, y = it["y"].Value<double>() / 304.8, z = (it["z"]?.Value<double>() ?? lv.Elevation * 304.8) / 304.8;
                        double rot = (it["rotation"]?.Value<double>() ?? 0) * Math.PI / 180;
                        FamilyInstance inst;
                        if (it["wallNormalDeg"] != null)
                        {
                            // 垂直參考面（法向 = wallNormalDeg，水平），面式族群掛在其上；面向與法向相同
                            double na = it["wallNormalDeg"].Value<double>() * Math.PI / 180;
                            var n = new XYZ(Math.Cos(na), Math.Sin(na), 0); var w = XYZ.BasisZ.CrossProduct(n);
                            var p = new XYZ(x, y, z);
                            var view = doc.ActiveView;
                            var rp = doc.Create.NewReferencePlane(p + w, p - w, XYZ.BasisZ, view);
                            rp.Name = "TNII-P-wall-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                            if (rp.Normal.DotProduct(n) < 0) rp.Flip();
                            inst = doc.Create.NewFamilyInstance(rp.GetReference(), p, w, sym);
                            doc.Regenerate();
                            if (inst.FacingOrientation.DotProduct(n) < -0.5 && inst.CanFlipFacing) inst.flipFacing();
                        }
                        else
                        {
                            inst = doc.Create.NewFamilyInstance(lv.GetPlaneReference(), new XYZ(x, y, lv.Elevation), new XYZ(Math.Cos(rot), Math.Sin(rot), 0), sym);
                            var off = inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                            if (off != null && !off.IsReadOnly) off.Set(z - lv.Elevation);
                        }
                        var schLv = inst.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM);
                        if (schLv != null && !schLv.IsReadOnly) schLv.Set(lv.Id);
                        if (it["comments"] != null) inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(it["comments"].ToString());
                        doc.Regenerate();
                        var lp = (inst.Location as LocationPoint)?.Point;
                        results.Add(new { Index = i, Id = inst.Id.GetIdValue(), Z = lp == null ? (double?)null : Math.Round(lp.Z * 304.8, 1), Facing = new[] { Math.Round(inst.FacingOrientation.X, 3), Math.Round(inst.FacingOrientation.Y, 3), Math.Round(inst.FacingOrientation.Z, 3) } });
                        ok++;
                    }
                    catch (Exception ex) { results.Add(new { Index = i, Error = ex.Message }); }
                }
                t.Commit();
            }
            return new { Requested = items.Count, Created = ok, Results = results };
        }

        private class HCand { public ElementId Id; public ElementId Sys; public XYZ A, B; public double R; }

        private object ConnectFixtures(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string cm = parameters["commentContains"]?.Value<string>();
            var rules = (parameters["rules"] as JArray ?? throw new Exception("請提供 rules")).Select(r => (
                fam: r["familyContains"]?.Value<string>() ?? "",
                pst: r["pipeSystemType"]?.Value<string>() ?? "",
                targets: (r["targetSystemTypeIds"] as JArray).Select(x => x.Value<IdType>()).ToList())).ToList();
            double maxDist = (parameters["maxDistMm"]?.Value<double>() ?? 5000) / 304.8;
            double maxDrop = (parameters["maxDropMm"]?.Value<double>() ?? 3500) / 304.8;
            double maxRise = (parameters["maxRiseMm"]?.Value<double>() ?? 6000) / 304.8;
            double sanSlope = parameters["sanitarySlope"]?.Value<double>() ?? 0.02;
            double stub = (parameters["stubMm"]?.Value<double>() ?? 150) / 304.8;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            double budget = parameters["timeBudgetSec"]?.Value<double>() ?? 280;
            int maxFix = parameters["maxFixtures"]?.Value<int>() ?? int.MaxValue;
            var sw = Stopwatch.StartNew();

            var allTargets = rules.SelectMany(r => r.targets).ToHashSet();
            var cands = new List<HCand>();
            foreach (var p in new FilteredElementCollector(doc).OfClass(typeof(Pipe)).Cast<Pipe>())
            {
                var sys = SysTypeOf(p); if (!allTargets.Contains(sys.GetIdValue())) continue;
                if (!IsNearHorizontalPipe(p, out var l)) continue;
                cands.Add(new HCand { Id = p.Id, Sys = sys, A = l.GetEndPoint(0), B = l.GetEndPoint(1), R = p.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).AsDouble() / 2 });
            }
            var fixtures = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .Where(f => f.MEPModel?.ConnectorManager != null && (string.IsNullOrEmpty(cm) || CommentOf(f).Contains(cm)))
                .Where(f => rules.Any(r => (f.Symbol.FamilyName ?? "").Contains(r.fam))).Take(maxFix).ToList();

            var done = new Dictionary<string, int>(); var fail = new Dictionary<string, int>();
            void Inc(Dictionary<string, int> d, string k) { d[k] = d.TryGetValue(k, out var v) ? v + 1 : 1; }
            var errs = new List<string>(); bool incomplete = false; string fatal = null; int conns = 0;

            using (var tg = new TransactionGroup(doc, "器具接管"))
            {
                tg.Start();
                try
                {
                    foreach (var f in fixtures)
                    {
                        if (sw.Elapsed.TotalSeconds > budget) { incomplete = true; break; }
                        var fam = f.Symbol.FamilyName ?? "";
                        var connIds = new List<int>();
                        foreach (Connector c in f.MEPModel.ConnectorManager.Connectors)
                            if (c.Domain == Domain.DomainPiping && c.ConnectorType == ConnectorType.End && !c.IsConnected) connIds.Add(c.Id);
                        int inSeen = 0;
                        foreach (int cid in connIds)
                        {
                            Connector fc = null;
                            foreach (Connector c in ((FamilyInstance)doc.GetElement(f.Id)).MEPModel.ConnectorManager.Connectors) if (c.Id == cid) { fc = c; break; }
                            if (fc == null || fc.IsConnected) continue;
                            string pst;
                            try { pst = fc.PipeSystemType.ToString(); }
                            catch (Exception ex0)
                            {
                                // 族群接頭未指定系統分類：依說明推定（外 → 排水；In → 第一個冷水、第二個熱水）
                                string ds = fc.Description ?? "";
                                pst = ds.Contains("外") || ds.ToLower().Contains("out") ? "Sanitary" : (inSeen++ == 0 ? "DomesticColdWater" : "DomesticHotWater");
                                if (errs.Count < 40) errs.Add("classify-fallback " + fam + " [" + ds + "] -> " + pst + " (" + ex0.Message.Split('.')[0] + ")");
                            }
                            if (pst == "UndefinedSystemType" || pst == "Global" || pst == "Fitting" || pst == "OtherPipe")
                            {
                                string ds = fc.Description ?? "";
                                pst = ds.Contains("外") || ds.ToLower().Contains("out") ? "Sanitary" : (inSeen++ == 0 ? "DomesticColdWater" : "DomesticHotWater");
                            }
                            var rule = rules.FirstOrDefault(r => fam.Contains(r.fam) && r.pst == pst);
                            if (rule.targets == null) { Inc(fail, "no_rule:" + pst); continue; }
                            conns++;
                            string key = rule.fam + ":" + pst;
                            bool san = pst == "Sanitary";
                            XYZ P0 = fc.Origin; XYZ d = fc.CoordinateSystem.BasisZ;
                            XYZ P1 = P0;                         // 垂直段起點
                            bool needStub = Math.Abs(d.Z) < 0.7;
                            if (!needStub && ((san && d.Z > 0) || (!san && d.Z < 0))) { Inc(fail, key + ":wrong_dir"); continue; }
                            if (needStub) { var dh = new XYZ(d.X, d.Y, 0).Normalize(); P1 = P0 + dh * stub; }
                            double rb = Math.Max(fc.Radius > 0 ? fc.Radius : (san ? 25 : 10) / 304.8, (san ? 20 : 10) / 304.8);   // FS 管件最小 20 mm
                            // 主管候選（依規則系統順序）
                            (double score, HCand c, XYZ q, double lat)? best = null;
                            foreach (var tsys in rule.targets)
                            {
                                foreach (var h in cands)
                                {
                                    if (h.Sys.GetIdValue() != tsys) continue;
                                    var ab = new XYZ(h.B.X - h.A.X, h.B.Y - h.A.Y, 0); double L = ab.GetLength(); if (L < 1e-6) continue;
                                    var abn = ab / L; var w = new XYZ(P1.X - h.A.X, P1.Y - h.A.Y, 0);
                                    double u = Dot2(w, abn), lat = Math.Abs(Cross2(abn, w));
                                    if (lat > maxDist) continue;
                                    double margin = h.R + rb * 2 + 100 / 304.8;
                                    if (u < margin || u > L - margin) continue;
                                    double zq = h.A.Z + (h.B.Z - h.A.Z) * u / L;
                                    double dz = zq - P1.Z;
                                    if (san ? (dz > -100 / 304.8 || dz < -maxDrop) : (dz < 100 / 304.8 || dz > maxRise)) continue;
                                    if (lat >= 30 / 304.8 && lat < h.R + rb * 3 + 50 / 304.8) continue;   // 太近（彎頭＋三通放不下）→ 找下一支
                                    double score = lat + 0.3 * Math.Abs(dz);
                                    if (best == null || score < best.Value.score) best = (score, h, new XYZ(h.A.X + abn.X * u, h.A.Y + abn.Y * u, zq), lat);
                                }
                                if (best != null) break;
                            }
                            if (best == null) { Inc(fail, key + ":no_main"); continue; }
                            var bb = best.Value;
                            bool direct = bb.lat < 30 / 304.8;
                            double legMin = bb.c.R + rb * 3 + 50 / 304.8;
                            if (!direct && bb.lat < legMin) { Inc(fail, key + ":too_close"); continue; }
                            if (dryRun) { Inc(done, key); continue; }
                            var FC = fc; var B = bb; var P1c = P1; bool stubC = needStub; double rbC = rb; bool sanC = san;
                            HCand newPiece = null;
                            string err = RunTx(doc, "器具接管", () =>
                            {
                                var main = (Pipe)doc.GetElement(B.c.Id);
                                var lvId = main.ReferenceLevel.Id; var sysId = SysTypeOf(main); var typeId = main.GetTypeId();
                                Pipe Mk(XYZ a, XYZ b)
                                {
                                    var p = Pipe.Create(doc, sysId, typeId, lvId, a, b);
                                    p.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).Set(rbC * 2);
                                    p.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set("TNII-P|器具支管|" + f.Id.GetIdValue());
                                    return p;
                                }
                                double zL = direct ? B.q.Z : B.q.Z + (sanC ? B.lat * sanSlope : 0);
                                XYZ V1 = new XYZ(P1c.X, P1c.Y, direct ? B.q.Z : zL);
                                if (direct) V1 = new XYZ(B.q.X, B.q.Y, B.q.Z);
                                if (Math.Abs(V1.Z - P1c.Z) < 100 / 304.8) throw new Exception("垂直段過短");
                                Pipe s0 = stubC ? Mk(FC.Origin, P1c) : null;
                                Pipe s1 = Mk(P1c, V1);
                                Pipe s2 = direct ? null : Mk(V1, B.q);
                                doc.Regenerate();
                                // 器具接頭
                                (stubC ? EndConnectorAt(s0, FC.Origin) : EndConnectorAt(s1, FC.Origin)).ConnectTo(FC);
                                if (stubC) doc.Create.NewElbowFitting(EndConnectorAt(s0, P1c), EndConnectorAt(s1, P1c));
                                if (!direct) doc.Create.NewElbowFitting(EndConnectorAt(s1, V1), EndConnectorAt(s2, V1));
                                // 主管三通
                                var newId = PlumbingUtils.BreakCurve(doc, main.Id, B.q);
                                doc.Regenerate();
                                var m2 = (Pipe)doc.GetElement(newId);
                                doc.Create.NewTeeFitting(EndConnectorAt(main, B.q), EndConnectorAt(m2, B.q), EndConnectorAt(direct ? s1 : s2, B.q));
                                var l1 = (Line)((LocationCurve)main.Location).Curve; var l2 = (Line)((LocationCurve)m2.Location).Curve;
                                B.c.A = l1.GetEndPoint(0); B.c.B = l1.GetEndPoint(1);
                                newPiece = new HCand { Id = newId, Sys = B.c.Sys, A = l2.GetEndPoint(0), B = l2.GetEndPoint(1), R = B.c.R };
                            });
                            if (err == null) { Inc(done, key); if (newPiece != null) cands.Add(newPiece); }
                            else
                            {
                                Inc(fail, key + ":tx"); if (errs.Count < 20) errs.Add(key + ": " + err);
                                // 失敗回滾：主管快取還原
                                var mm = doc.GetElement(B.c.Id) as Pipe;
                                if (mm != null) { var l = (Line)((LocationCurve)mm.Location).Curve; B.c.A = l.GetEndPoint(0); B.c.B = l.GetEndPoint(1); }
                            }
                        }
                    }
                }
                catch (Exception ex) { fatal = ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault(); incomplete = true; }
                if (dryRun) tg.RollBack(); else tg.Assimilate();
            }
            return new { DryRun = dryRun, Fatal = fatal, Incomplete = incomplete, Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
                Fixtures = fixtures.Count, Connectors = conns, MainCandidates = cands.Count, Done = done, Failed = fail, Errors = errs };
        }
    }
}
