using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    public partial class CommandExecutor
    {
        #region 共用座標（ProjectLocation.Get/SetProjectPosition）

        private const double FeetPerMeter = 1.0 / 0.3048;

        /// <summary>讀取 point（公釐）參數；省略時為內部原點。</summary>
        private static XYZ ReadProjectPositionPointMm(JObject parameters)
        {
            if (!(parameters?["point"] is JObject pt))
            {
                return XYZ.Zero;
            }
            double x = pt["x"]?.Value<double>() ?? 0;
            double y = pt["y"]?.Value<double>() ?? 0;
            double z = pt["z"]?.Value<double>() ?? 0;
            return new XYZ(x / 304.8, y / 304.8, z / 304.8);
        }

        private static object ProjectPositionToJson(ProjectPosition pp)
        {
            return new
            {
                EastWestM = Math.Round(pp.EastWest * 0.3048, 4),
                NorthSouthM = Math.Round(pp.NorthSouth * 0.3048, 4),
                ElevationM = Math.Round(pp.Elevation * 0.3048, 4),
                AngleDeg = Math.Round(pp.Angle * 180.0 / Math.PI, 6)
            };
        }

        private static object PointMmToJson(XYZ p)
        {
            return new
            {
                x = Math.Round(p.X * 304.8, 2),
                y = Math.Round(p.Y * 304.8, 2),
                z = Math.Round(p.Z * 304.8, 2)
            };
        }

        /// <summary>
        /// 唯讀：回傳指定點（預設內部原點）在作用中專案位置（共用座標）下的東西向、南北向、高程（公尺）與真北角（度）。
        /// </summary>
        private object GetProjectPosition(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            ProjectLocation loc = doc.ActiveProjectLocation
                ?? throw new Exception("找不到作用中的專案位置 (ActiveProjectLocation)");

            XYZ point = ReadProjectPositionPointMm(parameters);
            ProjectPosition pp = loc.GetProjectPosition(point);

            return new
            {
                ProjectLocation = loc.Name,
                PointMm = PointMmToJson(point),
                Position = ProjectPositionToJson(pp)
            };
        }

        /// <summary>
        /// 以 ProjectLocation.SetProjectPosition 設定指定點（預設內部原點）的共用座標，
        /// 等同 Revit 介面「管理 → 座標 → 指定點座標」。可寫入 TWD97 等大座標；不移動任何模型元素。
        /// elevationM、angleDeg 省略時沿用目前值。警告會被記錄並略過；錯誤則整筆回滾。
        /// </summary>
        private object SetProjectPosition(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            ProjectLocation loc = doc.ActiveProjectLocation
                ?? throw new Exception("找不到作用中的專案位置 (ActiveProjectLocation)");

            if (parameters["eastWestM"] == null || parameters["northSouthM"] == null)
            {
                throw new Exception("請指定 eastWestM 與 northSouthM（公尺）");
            }

            XYZ point = ReadProjectPositionPointMm(parameters);
            ProjectPosition before = loc.GetProjectPosition(point);

            double ewFt = parameters["eastWestM"].Value<double>() * FeetPerMeter;
            double nsFt = parameters["northSouthM"].Value<double>() * FeetPerMeter;
            double elevFt = parameters["elevationM"] != null
                ? parameters["elevationM"].Value<double>() * FeetPerMeter
                : before.Elevation;
            double angleRad = parameters["angleDeg"] != null
                ? parameters["angleDeg"].Value<double>() * Math.PI / 180.0
                : before.Angle;

            var messages = new List<string>();
            using (Transaction trans = new Transaction(doc, "設定專案座標"))
            {
                trans.Start();
                FailureHandlingOptions options = trans.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new ProjectPositionFailureCollector(messages));
                options.SetClearAfterRollback(true);
                trans.SetFailureHandlingOptions(options);

                loc.SetProjectPosition(point, new ProjectPosition(ewFt, nsFt, elevFt, angleRad));

                TransactionStatus status = trans.Commit();
                if (status != TransactionStatus.Committed)
                {
                    throw new Exception($"交易未提交（{status}）：{string.Join("；", messages)}");
                }
            }

            ProjectPosition after = loc.GetProjectPosition(point);

            return new
            {
                ProjectLocation = loc.Name,
                PointMm = PointMmToJson(point),
                Before = ProjectPositionToJson(before),
                After = ProjectPositionToJson(after),
                Warnings = messages,
                Message = "已設定專案座標；After 為交易提交後自 Revit 讀回的值"
            };
        }

        #endregion
    }

    /// <summary>記錄失敗訊息；警告略過，錯誤則要求回滾，避免 Revit 跳出對話框卡住 MCP。</summary>
    internal class ProjectPositionFailureCollector : IFailuresPreprocessor
    {
        private readonly List<string> _messages;

        public ProjectPositionFailureCollector(List<string> messages)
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
                if (severity == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(f);
                }
                else
                {
                    hasError = true;
                }
            }
            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
