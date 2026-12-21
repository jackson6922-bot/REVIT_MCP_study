using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
#if STEELAPI
using Autodesk.Revit.DB.Steel;
using Autodesk.Revit.DB.Structure;
using Autodesk.AdvanceSteel.CADAccess;
using Autodesk.AdvanceSteel.ConstructionTypes;
using Autodesk.AdvanceSteel.DocumentManagement;
using Autodesk.AdvanceSteel.Geometry;
using Autodesk.AdvanceSteel.Modelling;
using Autodesk.SteelConnectionsDB;
using Document = Autodesk.Revit.DB.Document;
using Transaction = Autodesk.Revit.DB.Transaction;
#endif

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        /// <summary>
        /// steel_tools：鋼構細部元件（Advance Steel 核心）。
        /// op=inspect {ids}：讀取板、銲道、螺栓、構材的 AS 幾何（mm，Revit 內部座標）與相連物件。
        /// op=create_bolts {connectIds, center, xDir, yDir, nx, ny, dx, dy, wx, wy, diameter, grade, standard, location(site|shop), dryRun}
        /// </summary>
        private object SteelTools(JObject p)
        {
#if STEELAPI
            SteelAsmResolver.Ensure();
            return SteelOps.Run(_uiApp.ActiveUIDocument.Document, p);
#else
            throw new Exception("此建置未包含 Advance Steel API（STEELAPI）");
#endif
        }
    }

#if STEELAPI
    internal static class SteelAsmResolver
    {
        private static bool _done;
        public static void Ensure()
        {
            if (_done) return;
            _done = true;
            string dir = Path.Combine(Path.GetDirectoryName(typeof(Autodesk.Revit.DB.Document).Assembly.Location) ?? "", "AddIns", "SteelConnections");
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                string n = new AssemblyName(e.Name).Name;
                var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == n);
                if (loaded != null) return loaded;
                string f = Path.Combine(dir, n + ".dll");
                return File.Exists(f) ? Assembly.LoadFrom(f) : null;
            };
        }
    }

    internal class CommandExecutor_RollbackProbe : IFailuresPreprocessor
    {
        public readonly List<string> Errors = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            bool err = false;
            foreach (var f in a.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning) { Warnings.Add(f.GetDescriptionText()); a.DeleteWarning(f); }
                else { err = true; Errors.Add(f.GetDescriptionText()); }
            }
            return err ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    internal static class SteelOps
    {
        const double MM = 304.8;

        static double[] P(Point3d p) => new[] { Math.Round(p.x, 1), Math.Round(p.y, 1), Math.Round(p.z, 1) };
        static double[] V(Vector3d v) => new[] { Math.Round(v.x, 4), Math.Round(v.y, 4), Math.Round(v.z, 4) };
        static Point3d ToP(JToken t) => new Point3d(t[0].Value<double>(), t[1].Value<double>(), t[2].Value<double>());
        static Vector3d ToV(JToken t) => new Vector3d(t[0].Value<double>(), t[1].Value<double>(), t[2].Value<double>()).Normalize();

        static FilerObject GetFiler(Document doc, ElementId id)
        {
            var e = doc.GetElement(id) ?? throw new Exception("找不到元素 " + id.GetIdValue());
            Guid g = SteelElementProperties.GetFabricationUniqueID(doc, new Reference(e));
            if (g == Guid.Empty) return null;
            string h = DocumentManager.GetCurrentDocument().CurrentDatabase.getUidDictionary().GetHandle(g);
            return string.IsNullOrEmpty(h) ? null : FilerObject.GetFilerObjectByHandle(h);
        }

        static long RevitIdOf(Document doc, FilerObject fo)
        {
            try { var r = SteelElementProperties.GetReference(doc, fo.GetUniqueId()); return r == null ? -1 : (long)r.ElementId.GetIdValue(); }
            catch { return -1; }
        }

        public static object Run(Document doc, JObject p)
        {
            string op = p["op"]?.Value<string>() ?? "inspect";
            switch (op)
            {
                case "inspect": return Inspect(doc, p);
                case "create_bolts": return CreateBolts(doc, p);
                case "connection_info": return ConnectionInfo(doc, p);
                case "create_connection": return CreateConnection(doc, p);
                case "set_sub_params": return SetSubParams(doc, p);
                default: throw new Exception("未知 op: " + op);
            }
        }

        // ---------- 接頭（StructuralConnectionHandler） ----------

        static string ParamName(Document doc, ElementId pid)
        {
            long v = (long)pid.GetIdValue();
            if (v < 0) { try { return LabelUtils.GetLabelFor((BuiltInParameter)(int)v) + " [" + ((BuiltInParameter)(int)v) + "]"; } catch { return v.ToString(); } }
            return doc.GetElement(pid)?.Name ?? v.ToString();
        }

        static object PV(ParameterValue pv)
        {
            switch (pv)
            {
                case IntegerParameterValue i: return i.Value;
                case DoubleParameterValue d: return Math.Round(d.Value, 6);
                case StringParameterValue s: return s.Value;
                case ElementIdParameterValue e: return (long)e.Value.GetIdValue();
                default: return pv?.ToString();
            }
        }

        static object DescribeConnection(Document doc, StructuralConnectionHandler h, bool withParams)
        {
            var subs = new List<object>();
            if (withParams)
            {
                int idx = 0;
                foreach (var s in h.GetSubelements())
                {
                    var ps = new List<object>();
                    foreach (var pid in s.GetAllParameters())
                    {
                        object val; try { val = PV(s.GetParameterValue(pid)); } catch (Exception ex) { val = "ERR " + ex.Message; }
                        bool ro = false;
                        ps.Add(new { id = (long)pid.GetIdValue(), name = ParamName(doc, pid), value = val, ro });
                    }
                    subs.Add(new { index = idx++, category = s.Category?.Name, typeId = (long)s.TypeId.GetIdValue(), uid = s.UniqueId, parameters = ps });
                }
            }
            var t = doc.GetElement(h.GetTypeId());
            return new
            {
                id = (long)h.Id.GetIdValue(),
                type = t?.Name,
                connected = h.GetConnectedElementIds().Select(x => (long)x.GetIdValue()).ToArray(),
                origin = h.GetOrigin() is XYZ o ? new[] { Math.Round(o.X * MM, 1), Math.Round(o.Y * MM, 1), Math.Round(o.Z * MM, 1) } : null,
                subelements = subs
            };
        }

        static object ConnectionInfo(Document doc, JObject p)
        {
            var res = new List<object>();
            foreach (var t in (JArray)p["ids"])
            {
                var h = doc.GetElement(new ElementId((IdType)t.Value<long>())) as StructuralConnectionHandler;
                res.Add(h == null ? (object)new { id = t.Value<long>(), error = "不是 StructuralConnectionHandler" } : DescribeConnection(doc, h, p["withParams"]?.Value<bool>() ?? true));
            }
            return new { Success = true, items = res };
        }

        /// <summary>{ids:[主構材, 次構材...], typeName | typeId, deleteIds:[...], dryRun}；整組一個交易，失敗回滾。</summary>
        static object CreateConnection(Document doc, JObject p)
        {
            bool dryRun = p["dryRun"]?.Value<bool>() ?? true;
            var ids = ((JArray)p["ids"]).Select(t => new ElementId((IdType)t.Value<long>())).ToList();
            ElementId typeId;
            if (p["typeId"] != null) typeId = new ElementId((IdType)p["typeId"].Value<long>());
            else
            {
                string tn = p["typeName"]?.Value<string>() ?? throw new Exception("請提供 typeName 或 typeId");
                var types = new FilteredElementCollector(doc).OfClass(typeof(StructuralConnectionHandlerType)).Cast<ElementType>().ToList();
                var hit = types.FirstOrDefault(x => x.Name == tn) ?? throw new Exception("找不到接頭類型 " + tn + "；現有: " + string.Join(", ", types.Select(x => x.Name).Distinct()));
                typeId = hit.Id;
            }
            var del = (p["deleteIds"] as JArray)?.Select(t => new ElementId((IdType)t.Value<long>())).ToList() ?? new List<ElementId>();
            if (dryRun)
                return new { Success = true, dryRun, typeId = (long)typeId.GetIdValue(), typeName = doc.GetElement(typeId)?.Name, members = ids.Select(x => doc.GetElement(x)?.Name + " #" + x.GetIdValue()).ToArray(), delete = del.Select(x => (long)x.GetIdValue()).ToArray() };

            var fp = new CommandExecutor_RollbackProbe();
            ElementId newId;
            using (var t = new Transaction(doc, "AI: 加入接頭"))
            {
                var fo = t.GetFailureHandlingOptions(); fo.SetFailuresPreprocessor(fp); fo.SetClearAfterRollback(true); t.SetFailureHandlingOptions(fo);
                t.Start();
                if (del.Count > 0) doc.Delete(del);
                var h = StructuralConnectionHandler.Create(doc, ids, typeId);
                newId = h.Id;
                var st = t.Commit();
                if (st != TransactionStatus.Committed) throw new Exception("交易未提交（" + st + "）: " + string.Join(" | ", fp.Errors));
            }
            var hh = doc.GetElement(newId) as StructuralConnectionHandler ?? throw new Exception("接頭建立後消失（被回滾）: " + string.Join(" | ", fp.Errors));
            return new { Success = true, dryRun, warnings = fp.Warnings, connection = DescribeConnection(doc, hh, true) };
        }

        /// <summary>{id, sets:[{sub: index, param: id, value, kind:int|double|string|id}], dryRun}；dryRun 預設 true，只試跑後回滾。</summary>
        static object SetSubParams(Document doc, JObject p)
        {
            var h = doc.GetElement(new ElementId((IdType)p["id"].Value<long>())) as StructuralConnectionHandler ?? throw new Exception("不是接頭");
            var subs = h.GetSubelements();
            // 與其他 op 一致：預設只試跑（套用後讀回結果，再回滾），要寫入必須明確給 dryRun=false
            bool dryRun = p["dryRun"]?.Value<bool>() ?? true;
            var log = new List<string>();
            object connection;
            using (var t = new Transaction(doc, "AI: 修改接頭參數"))
            {
                t.Start();
                foreach (var s in (JArray)p["sets"])
                {
                    var sub = subs[s["sub"].Value<int>()];
                    var pid = new ElementId((IdType)s["param"].Value<long>());
                    string kind = s["kind"]?.Value<string>() ?? "double";
                    ParameterValue v = kind == "int" ? new IntegerParameterValue(s["value"].Value<int>())
                        : kind == "string" ? new StringParameterValue(s["value"].Value<string>())
                        : kind == "id" ? (ParameterValue)new ElementIdParameterValue(new ElementId((IdType)s["value"].Value<long>()))
                        : new DoubleParameterValue(s["value"].Value<double>());
                    sub.SetParameterValue(pid, v);
                    log.Add($"sub{s["sub"]} {ParamName(doc, pid)} = {s["value"]}");
                }
                if (dryRun)
                {
                    doc.Regenerate();
                    connection = DescribeConnection(doc, (StructuralConnectionHandler)doc.GetElement(h.Id), true);
                    t.RollBack();
                }
                else
                {
                    var st = t.Commit();
                    if (st != TransactionStatus.Committed) throw new Exception("交易未提交（" + st + "）");
                    connection = DescribeConnection(doc, (StructuralConnectionHandler)doc.GetElement(h.Id), true);
                }
            }
            return new { Success = true, dryRun, log, connection };
        }

        static object Describe(Document doc, Element e, FilerObject fo)
        {
            var d = new Dictionary<string, object>
            {
                ["revitId"] = (long)e.Id.GetIdValue(),
                ["category"] = e.Category?.Name,
                ["name"] = e.Name,
            };
            if (e.Location is LocationCurve lc)
            {
                d["revitStart"] = new[] { Math.Round(lc.Curve.GetEndPoint(0).X * MM, 1), Math.Round(lc.Curve.GetEndPoint(0).Y * MM, 1), Math.Round(lc.Curve.GetEndPoint(0).Z * MM, 1) };
                d["revitEnd"] = new[] { Math.Round(lc.Curve.GetEndPoint(1).X * MM, 1), Math.Round(lc.Curve.GetEndPoint(1).Y * MM, 1), Math.Round(lc.Curve.GetEndPoint(1).Z * MM, 1) };
            }
            if (fo == null) { d["fabrication"] = false; return d; }
            d["handle"] = fo.Handle;
            d["asType"] = fo.Type().ToString();
            try { if (fo is ConstructionElement ce) d["center"] = P(ce.CenterPoint); } catch (Exception ex) { d["centerErr"] = ex.Message; }
            try
            {
                if (fo is ActiveConstructionElement ace)
                {
                    ace.CS.GetCoordSystem(out Point3d o, out Vector3d x, out Vector3d y, out Vector3d z);
                    d["cs"] = new { o = P(o), x = V(x), y = V(y), z = V(z) };
                }
            }
            catch (Exception ex) { d["csErr"] = ex.Message; }
            try
            {
                if (fo is PlateBase pl)
                {
                    pl.GetBaseContourPolygon(0, out Point3d[] pts);
                    d["plate"] = new { pl.Thickness, pl.Length, pl.Width, normal = V(pl.PlateNormal), contour = pts?.Select(P).ToArray() };
                }
                if (fo is Beam bm)
                    d["beam"] = new { bm.ProfName, start = P(bm.GetPointAtStart()), end = P(bm.GetPointAtEnd()) };
                if (fo is WeldPattern wp)
                    d["weld"] = new { center = P(wp.GetCenterPoint()), wp.Length, wp.Thickness, loc = wp.AssemblyLocation.ToString() };
                if (fo is ScrewBoltPattern sb)
                {
                    sb.GetMidpoints(out Point3d[] mids);
                    d["bolt"] = new { sb.Standard, sb.Grade, sb.ScrewDiameter, sb.ScrewLength, sb.NumberOfScrews, loc = sb.AssemblyLocation.ToString(), normal = V(sb.Normal), mids = mids?.Select(P).ToArray() };
                }
            }
            catch (Exception ex) { d["geomErr"] = ex.Message; }
            try
            {
                if (fo is AtomicElement ae)
                {
                    ae.GetConnectedObjects(out var objs, AtomicElement.eAssemblyLocation.kUnknown);
                    d["connected"] = Ids(doc, objs);
                    try { ae.GetConnectedElements(out var ce2, 0); d["connectedElements"] = Ids(doc, ce2); } catch (Exception ex) { d["connElemErr"] = ex.Message; }
                }
            }
            catch (Exception ex) { d["connErr"] = ex.Message; }
            return d;
        }

        static object Ids(Document doc, System.Collections.IEnumerable list)
        {
            var r = new List<object>();
            if (list == null) return r;
            foreach (var o in list)
            {
                FilerObject f = o as FilerObject;
                if (f == null && o is Autodesk.AdvanceSteel.CADLink.Database.ObjectId oid) f = FilerObject.GetFilerObject(oid);
                if (f == null) { r.Add(o?.ToString()); continue; }
                r.Add(new { handle = f.Handle, type = f.Type().ToString(), revitId = RevitIdOf(doc, f) });
            }
            return r;
        }

        static object Inspect(Document doc, JObject p)
        {
            var ids = (p["ids"] as JArray ?? throw new Exception("請提供 ids")).Select(t => new ElementId((IdType)t.Value<long>())).ToList();
            var res = new List<object>();
            using (var ft = new FabricationTransaction(doc, true, "steel inspect"))
            {
                foreach (var id in ids)
                {
                    var e = doc.GetElement(id);
                    if (e == null) { res.Add(new { revitId = (long)id.GetIdValue(), error = "not found" }); continue; }
                    try { res.Add(Describe(doc, e, GetFiler(doc, id))); }
                    catch (Exception ex) { res.Add(new { revitId = (long)id.GetIdValue(), error = ex.Message }); }
                }
            }
            return new { Success = true, units = "mm (Revit internal coords)", items = res };
        }

        static object CreateBolts(Document doc, JObject p)
        {
            bool dryRun = p["dryRun"]?.Value<bool>() ?? true;
            var connIds = (p["connectIds"] as JArray ?? throw new Exception("請提供 connectIds")).Select(t => new ElementId((IdType)t.Value<long>())).ToList();
            Point3d c = ToP(p["center"] ?? throw new Exception("請提供 center [x,y,z] mm"));
            Vector3d vx = ToV(p["xDir"] ?? throw new Exception("請提供 xDir"));
            Vector3d vy = ToV(p["yDir"] ?? throw new Exception("請提供 yDir"));
            int nx = p["nx"]?.Value<int>() ?? 2, ny = p["ny"]?.Value<int>() ?? 2;
            double dx = p["dx"]?.Value<double>() ?? 75, dy = p["dy"]?.Value<double>() ?? 75;
            double wx = p["wx"]?.Value<double>() ?? 40, wy = p["wy"]?.Value<double>() ?? 40;
            double dia = p["diameter"]?.Value<double>() ?? 20;
            string grade = p["grade"]?.Value<string>(), standard = p["standard"]?.Value<string>();
            var loc = (p["location"]?.Value<string>() ?? "site") == "shop" ? AtomicElement.eAssemblyLocation.kInShop : AtomicElement.eAssemblyLocation.kOnSite;

            // 將 yDir 正交化到 xDir
            double dot = vx.x * vy.x + vx.y * vy.y + vx.z * vy.z;
            vy = new Vector3d(vy.x - dot * vx.x, vy.y - dot * vx.y, vy.z - dot * vx.z).Normalize();
            double hl = (nx - 1) * dx / 2.0 + wx, hh = (ny - 1) * dy / 2.0 + wy;
            var p1 = new Point3d(c.x - hl * vx.x - hh * vy.x, c.y - hl * vx.y - hh * vy.y, c.z - hl * vx.z - hh * vy.z);
            var p2 = new Point3d(c.x + hl * vx.x + hh * vy.x, c.y + hl * vx.y + hh * vy.y, c.z + hl * vx.z + hh * vy.z);

            var log = new List<string>();
            object created = null;
            string guidStr = null;
            using (var ft = new FabricationTransaction(doc, dryRun, "AI: 建立螺栓"))
            {
                var parts = new List<FilerObject>();
                foreach (var id in connIds)
                {
                    var f = GetFiler(doc, id);
                    if (f == null)
                    {
                        if (dryRun) { log.Add($"{id.GetIdValue()} 尚無鋼構製造資訊（實際建立時會補上）"); continue; }
                        SteelElementProperties.AddFabricationInformationForRevitElements(doc, new List<ElementId> { id });
                        f = GetFiler(doc, id) ?? throw new Exception($"{id.GetIdValue()} 無法取得鋼構物件");
                    }
                    parts.Add(f);
                    log.Add($"{id.GetIdValue()} → {f.Type()} {f.Handle}");
                }
                if (dryRun)
                {
                    ft.CancelTransaction();
                    return new { Success = true, dryRun, corner1 = P(p1), corner2 = P(p2), normal = V(vx.CrossProduct(vy)), log };
                }

                var bolts = new FinitRectScrewBoltPattern(p1, p2, vx, vy);
                if (!string.IsNullOrEmpty(standard)) bolts.Standard = standard;
                if (!string.IsNullOrEmpty(grade)) { try { bolts.Grade = grade; } catch (Exception ex) { log.Add("Grade 設定失敗: " + ex.Message); } }
                bolts.ScrewDiameter = dia;
                bolts.Nx = nx; bolts.Ny = ny; bolts.Dx = dx; bolts.Dy = dy;
                try { bolts.Wx = wx; bolts.Wy = wy; } catch (Exception ex) { log.Add("Wx/Wy: " + ex.Message); }
                bolts.WriteToDb();
                bolts.Connect(parts.ToArray(), loc);
                bolts.AssemblyLocation = loc;
                bolts.GetMidpoints(out Point3d[] mids);
                created = new { bolts.Handle, bolts.Standard, bolts.Grade, bolts.ScrewDiameter, bolts.ScrewLength, bolts.NumberOfScrews, center = P(bolts.Center), normal = V(bolts.Normal), mids = mids?.Select(P).ToArray() };
                guidStr = bolts.GetUniqueId().ToString();
                ft.Commit();
            }
            long newId = -1;
            try { var r = SteelElementProperties.GetReference(doc, new Guid(guidStr)); if (r != null) newId = (long)r.ElementId.GetIdValue(); } catch (Exception ex) { log.Add("取回 Revit 元素: " + ex.Message); }
            return new { Success = true, dryRun, newElementId = newId, bolts = created, log };
        }
    }
#endif
}
