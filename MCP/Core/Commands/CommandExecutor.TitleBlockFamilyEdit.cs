using System;
using System.Collections.Generic;
using System.IO;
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
        #region 圖框族文字編輯 (edit_titleblock_family)

        /// <summary>載回時覆蓋同名圖框族（只會是本命令剛編輯過的那一個家族）。</summary>
        private class TitleBlockFamilyLoadOptions : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
            {
                overwriteParameterValues = false;   // 圖紙上的實例參數值保留
                return true;
            }

            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            {
                source = FamilySource.Family;
                overwriteParameterValues = false;
                return true;
            }
        }

        private static IdType TbId(ElementId id)
        {
#if REVIT2025_OR_GREATER
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }

        private const double TbFtToMm = 304.8;

        /// <summary>
        /// 列出（dryRun，預設）或編輯圖框族內的文字與標籤：
        ///   dryRun=true  → EditFamily 開家族文件，只讀，列出文字／標籤元件與其類型（字高 mm、寬度、外框），不存檔就關閉；不寫任何檔案。
        ///   dryRun=false → 先把家族另存備份到 backupFolder，再於家族文件內：刪除 deleteIds 或文字含 deleteTextContains 的 TextNote、
        ///                  依 setTypeParams 改類型參數（長度以 mm 給），最後 LoadFamily 覆蓋載回專案（保留實例參數值）。
        /// 參數：familyName（必填）、dryRun、backupFolder、deleteIds[]、deleteTextContains[]、setTypeParams[{typeId,param,valueMm}]、
        ///       duplicateTypes[{sourceTypeId,newName,elementIds[]}]（複製文字類型並只指派給指定元件，避免改到共用同一類型的其他標籤）。
        /// </summary>
        private object EditTitleBlockFamily(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string familyName = parameters["familyName"]?.Value<string>();
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? true;
            string backupFolder = parameters["backupFolder"]?.Value<string>();
            var deleteIds = (parameters["deleteIds"] as JArray)?.Select(x => x.Value<IdType>()).ToList() ?? new List<IdType>();
            var deleteTextContains = (parameters["deleteTextContains"] as JArray)?.Select(x => x.Value<string>()).Where(s => !string.IsNullOrEmpty(s)).ToList() ?? new List<string>();
            var setTypeParams = (parameters["setTypeParams"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();
            var duplicateTypes = (parameters["duplicateTypes"] as JArray)?.OfType<JObject>().ToList() ?? new List<JObject>();

            if (string.IsNullOrEmpty(familyName)) throw new Exception("請指定 familyName");
            if (doc.IsFamilyDocument) throw new Exception("作用中文件是家族文件；請在專案文件中執行");

            Family fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                .FirstOrDefault(f => f.Name == familyName);
            if (fam == null) throw new Exception($"專案內找不到家族 '{familyName}'");
            if (fam.FamilyCategoryId == null || TbId(fam.FamilyCategoryId) != (IdType)(int)BuiltInCategory.OST_TitleBlocks)
                throw new Exception($"家族 '{familyName}' 不是圖框族（類別 {fam.FamilyCategory?.Name}）");
            if (!fam.IsEditable) throw new Exception($"家族 '{familyName}' 不可編輯");
            if (!dryRun)
            {
                if (string.IsNullOrEmpty(backupFolder)) throw new Exception("dryRun=false 時必須提供 backupFolder（先備份家族檔）");
                Directory.CreateDirectory(backupFolder);
            }

            Document famDoc = null;
            try
            {
                // EditFamily 不可在專案 Transaction 內呼叫
                famDoc = doc.EditFamily(fam);
                var before = ListTitleBlockTexts(famDoc);
                if (dryRun)
                {
                    return new { Success = true, DryRun = true, FamilyName = familyName, Message = "只讀：已列出家族內文字與標籤，未修改、未存檔、未載回", Texts = before.Item1, TextTypes = before.Item2 };
                }

                // SaveAs 會把家族文件改名為檔名；檔名必須＝家族名，LoadFamily 才會覆蓋原家族而不是新增一個家族。
                // 所以備份放在時間戳子資料夾內、檔名維持原家族名。
                string backupDir = Path.Combine(backupFolder, $"{SanitizeFileName(familyName)}_backup_{DateTime.Now:yyyyMMdd_HHmmss}");
                Directory.CreateDirectory(backupDir);
                string backupPath = Path.Combine(backupDir, familyName + ".rfa");
                famDoc.SaveAs(backupPath, new SaveAsOptions { OverwriteExistingFile = false });

                var deleted = new List<object>();
                var typeChanges = new List<object>();
                var duplicated = new List<object>();
                using (Transaction t = new Transaction(famDoc, "編輯圖框族文字"))
                {
                    t.Start();
                    // 1. 複製文字類型並改指派（只影響指定元件）
                    foreach (var d in duplicateTypes)
                    {
                        var src = famDoc.GetElement(new ElementId(d["sourceTypeId"].Value<IdType>())) as ElementType;
                        if (src == null) throw new Exception($"找不到來源類型 {d["sourceTypeId"]}");
                        string newName = d["newName"].Value<string>();
                        var exist = new FilteredElementCollector(famDoc).WhereElementIsElementType().FirstOrDefault(x => x.Name == newName && x.GetType() == src.GetType());
                        ElementType nt = exist as ElementType ?? src.Duplicate(newName);
                        var reassigned = new List<IdType>();
                        foreach (var eid in (d["elementIds"] as JArray ?? new JArray()).Select(x => x.Value<IdType>()))
                        {
                            Element el = famDoc.GetElement(new ElementId(eid));
                            if (el == null) throw new Exception($"找不到元件 {eid}");
                            el.ChangeTypeId(nt.Id);
                            reassigned.Add(eid);
                        }
                        duplicated.Add(new { SourceTypeId = TbId(src.Id), NewTypeId = TbId(nt.Id), NewName = newName, Reassigned = reassigned });
                    }
                    // 2. 改類型參數（長度 mm → ft）
                    foreach (var s in setTypeParams)
                    {
                        ElementType et = null;
                        if (s["typeId"] != null) et = famDoc.GetElement(new ElementId(s["typeId"].Value<IdType>())) as ElementType;
                        if (et == null && s["typeName"] != null)
                            et = new FilteredElementCollector(famDoc).WhereElementIsElementType().Cast<ElementType>().FirstOrDefault(x => x.Name == s["typeName"].Value<string>());
                        if (et == null) throw new Exception($"找不到類型 {s}");
                        string pn = s["param"].Value<string>();
                        Parameter p = et.LookupParameter(pn) ?? (pn == "Text Size" ? et.get_Parameter(BuiltInParameter.TEXT_SIZE) : null);
                        if (p == null || p.IsReadOnly) throw new Exception($"類型 {et.Name} 沒有可寫參數 {pn}");
                        double old = p.AsDouble() * TbFtToMm;
                        p.Set(s["valueMm"].Value<double>() / TbFtToMm);
                        typeChanges.Add(new { TypeId = TbId(et.Id), TypeName = et.Name, Param = pn, OldMm = Math.Round(old, 3), NewMm = Math.Round(p.AsDouble() * TbFtToMm, 3) });
                    }
                    // 3. 刪除文字
                    var toDelete = new HashSet<IdType>(deleteIds);
                    if (deleteTextContains.Count > 0)
                        foreach (TextNote tn in new FilteredElementCollector(famDoc).OfClass(typeof(TextNote)).Cast<TextNote>())
                            if (deleteTextContains.Any(k => (tn.Text ?? "").Contains(k))) toDelete.Add(TbId(tn.Id));
                    foreach (var id in toDelete)
                    {
                        Element el = famDoc.GetElement(new ElementId(id));
                        if (el == null) throw new Exception($"找不到要刪除的元件 {id}");
                        string txt = (el as TextElement)?.Text;
                        famDoc.Delete(el.Id);
                        deleted.Add(new { Id = id, Class = el.GetType().Name, Text = txt });
                    }
                    t.Commit();
                }
                var after = ListTitleBlockTexts(famDoc);

                // 4. 載回專案（覆蓋同名家族；不在專案 Transaction 內）
                IdType famIdBefore = TbId(fam.Id);   // 載回覆蓋後 fam 物件失效，先記下 Id
                string famDocName = Path.GetFileNameWithoutExtension(famDoc.PathName ?? "");
                if (famDocName != familyName) throw new Exception($"家族文件名稱 '{famDocName}' ≠ '{familyName}'，載回會新增家族而非覆蓋；已停止，專案未變更");
                Family loaded = famDoc.LoadFamily(doc, new TitleBlockFamilyLoadOptions());
                if (loaded == null) throw new Exception("LoadFamily 失敗（家族未載回）；專案未變更，家族備份在 " + backupPath);
                if (TbId(loaded.Id) != famIdBefore) throw new Exception($"LoadFamily 新增了家族 {TbId(loaded.Id)} '{loaded.Name}'，未覆蓋原家族 {famIdBefore}；請刪除該新家族");

                return new
                {
                    Success = true, DryRun = false, FamilyName = familyName, Backup = backupPath,
                    Deleted = deleted, TypeChanges = typeChanges, Duplicated = duplicated,
                    LoadedFamilyId = TbId(loaded.Id), TextsAfter = after.Item1, TextTypesAfter = after.Item2
                };
            }
            finally
            {
                if (famDoc != null && famDoc.IsValidObject) famDoc.Close(false);
            }
        }

        /// <summary>列出家族文件內的文字／標籤元件與文字類型（只讀）。</summary>
        private static Tuple<List<object>, List<object>> ListTitleBlockTexts(Document famDoc)
        {
            var texts = new List<object>();
            var typeIds = new HashSet<IdType>();
            foreach (Element e in new FilteredElementCollector(famDoc).WhereElementIsNotElementType())
            {
                string cls = e.GetType().Name;
                bool isText = e is TextElement || cls.IndexOf("Label", StringComparison.OrdinalIgnoreCase) >= 0
                              || (e.Category != null && TbId(e.Category.Id) == (IdType)(int)BuiltInCategory.OST_TextNotes);
                if (!isText) continue;
                string txt = null; try { txt = (e as TextElement)?.Text; } catch { }
                ElementId tid = e.GetTypeId();
                Element te = tid != ElementId.InvalidElementId ? famDoc.GetElement(tid) : null;
                if (te != null) typeIds.Add(TbId(tid));
                double? sizeMm = null;
                var sp = te?.get_Parameter(BuiltInParameter.TEXT_SIZE);
                if (sp != null) sizeMm = Math.Round(sp.AsDouble() * TbFtToMm, 3);
                object bb = null;
                View ov = e.OwnerViewId != ElementId.InvalidElementId ? famDoc.GetElement(e.OwnerViewId) as View : null;
                BoundingBoxXYZ b = null; try { b = e.get_BoundingBox(ov); } catch { }
                if (b != null) bb = new { MinX = Math.Round(b.Min.X * TbFtToMm, 1), MinY = Math.Round(b.Min.Y * TbFtToMm, 1), MaxX = Math.Round(b.Max.X * TbFtToMm, 1), MaxY = Math.Round(b.Max.Y * TbFtToMm, 1) };
                double? widthMm = null; try { if (e is TextElement tx) widthMm = Math.Round(tx.Width * TbFtToMm, 2); } catch { }
                texts.Add(new { Id = TbId(e.Id), Class = cls, Category = e.Category?.Name, Text = txt, TypeId = te != null ? TbId(tid) : (IdType)(-1), TypeName = te?.Name, TextSizeMm = sizeMm, WidthMm = widthMm, BBoxMm = bb });
            }
            var types = new List<object>();
            foreach (var id in typeIds)
            {
                Element te = famDoc.GetElement(new ElementId(id));
                var sp = te.get_Parameter(BuiltInParameter.TEXT_SIZE);
                types.Add(new { Id = id, Class = te.GetType().Name, Name = te.Name, TextSizeMm = sp != null ? Math.Round(sp.AsDouble() * TbFtToMm, 3) : (double?)null });
            }
            return Tuple.Create(texts, types);
        }

        #endregion
    }
}
