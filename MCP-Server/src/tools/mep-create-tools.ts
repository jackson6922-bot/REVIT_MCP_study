import { Tool } from "@modelcontextprotocol/sdk/types.js";

const xyz = { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3, description: "[x,y,z] mm（z 為絕對高程）" };

/** MEP 幾何建立：風管、水管、電纜架、導線管直段，以及設備/電盤方塊。 */
export const mepCreateTools: Tool[] = [
    {
        name: "get_mep_types",
        description: "列出專案中的風管類型、水管類型、電纜架類型、導線管類型、機械系統類型（風管）、管路系統類型，以及機械設備/電氣設備/風管配件/水管配件族群類型（唯讀）。nameFilter 可部分比對名稱。",
        inputSchema: {
            type: "object",
            properties: { nameFilter: { type: "string", description: "名稱部分比對（不分大小寫）" } },
        },
    },
    {
        name: "create_mep_curves",
        description: "批次建立 MEP 直段：kind = duct / pipe / cable_tray / conduit。座標為 mm 世界座標，z 為絕對高程。duct/pipe 需系統類型（systemTypeId 或 systemTypeName）。單一交易，出錯元素自動刪除不整批回滾；warnings 自動略過。connectElbows=true 時對同批端點重合且不平行的兩段加彎頭（另一個交易）。可 Ctrl+Z。建議每批 ≤ 800 筆。",
        inputSchema: {
            type: "object",
            properties: {
                items: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            kind: { type: "string", enum: ["duct", "pipe", "cable_tray", "conduit"] },
                            typeId: { type: "integer" }, typeName: { type: "string" },
                            systemTypeId: { type: "integer" }, systemTypeName: { type: "string" },
                            levelName: { type: "string" },
                            start: xyz, end: xyz,
                            width: { type: "number", description: "矩形風管/電纜架寬 mm" },
                            height: { type: "number", description: "矩形風管/電纜架高 mm" },
                            diameter: { type: "number", description: "圓風管/水管/導線管直徑 mm" },
                            mark: { type: "string" }, comments: { type: "string" },
                            params: { type: "object", description: "其他實例參數 {參數名: 值}；長度類以 mm" },
                        },
                    },
                },
                defaults: { type: "object", description: "所有 item 共用的預設欄位（item 欄位優先）" },
                connectElbows: { type: "boolean", default: false },
                tolMm: { type: "number", default: 5, description: "端點重合容差 mm" },
                minLengthMm: { type: "number", default: 30, description: "短於此長度的段略過" },
                returnIds: { type: "boolean", default: true },
                dryRun: { type: "boolean", default: false },
            },
            required: ["items"],
        },
    },
    {
        name: "create_box_elements",
        description: "以 DirectShape 建立矩形方塊（設備、電盤等 LOD200 外框）。category 例：MechanicalEquipment、ElectricalEquipment、GenericModel。center [x,y] mm、baseZ 絕對高程 mm、size [L,W,H] mm、rotationDeg。可設 name、mark、comments、params。可 Ctrl+Z。",
        inputSchema: {
            type: "object",
            properties: {
                items: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            category: { type: "string" }, name: { type: "string" },
                            center: { type: "array", items: { type: "number" } },
                            baseZ: { type: "number" },
                            size: { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3 },
                            rotationDeg: { type: "number" },
                            mark: { type: "string" }, comments: { type: "string" },
                            params: { type: "object" },
                        },
                    },
                },
                defaults: { type: "object" },
            },
            required: ["items"],
        },
    },
    {
        name: "get_routing_preferences",
        description: "讀取管類型／風管類型的佈管偏好（Segments、Elbows、Junctions、Crosses、Transitions、Unions、MechanicalJoints、Caps 各群組規則、零件名稱、尺寸範圍 mm、PreferredJunction）。typeIds 省略時列出全部管與風管類型。唯讀。",
        inputSchema: { type: "object", properties: { typeIds: { type: "array", items: { type: "integer" } } } },
    },
    {
        name: "set_routing_preferences",
        description: "設定佈管偏好。items: [{ typeId, newName?（給了先複製類型，同名已存在則沿用）, preferredJunction?: 'Tee'|'Tap', groups: { Elbows|Junctions|Transitions|Unions|Crosses|Caps|MechanicalJoints: [{ symbolId, minMm?, maxMm?, description? }] } }]。列出的群組先清空再依序加入（尺寸範圍為主要尺寸 mm，省略為全部尺寸）；Segments 不可改。回傳 TypeId。可 Ctrl+Z。",
        inputSchema: { type: "object", properties: { items: { type: "array", items: { type: "object" } } }, required: ["items"] },
    },
    {
        name: "change_mep_curve_type",
        description: "批次更換管／風管類型。category: 'pipe'|'duct'，newTypeId；以 systemTypeId、levelName 或 elementIds 篩選。回傳 Matched / Changed / Failed。可 Ctrl+Z。",
        inputSchema: {
            type: "object",
            properties: {
                category: { type: "string", enum: ["pipe", "duct"] }, newTypeId: { type: "integer" },
                systemTypeId: { type: "integer" }, levelName: { type: "string" }, elementIds: { type: "array", items: { type: "integer" } },
            },
            required: ["category", "newTypeId"],
        },
    },
    {
        name: "connect_mep_fittings",
        description: "在既有水平管或風管之間補管件（依類型的佈管偏好選族群）。第0輪 merge：同系統同尺寸共線相對的兩段合併。第1輪 elbow：兩自由端延伸/修剪到交點加彎頭；transition：共線不同尺寸移到中點加變徑。第2輪 tee：自由端垂直指向另一段管身時延伸、打斷主管加三通。每筆獨立交易，失敗只回滾該筆（回傳 FailedPoints，可傳回 excludePoints 下次略過）；整批一次 Ctrl+Z。超過 timeBudgetSec 會停止並回 Incomplete=true，可再呼叫續做。建議依 levelName + systemTypeId 分批。",
        inputSchema: {
            type: "object",
            properties: {
                category: { type: "string", enum: ["pipe", "duct"] }, levelName: { type: "string" }, systemTypeId: { type: "integer" },
                elementIds: { type: "array", items: { type: "integer" } },
                maxGapMm: { type: "number", default: 1500 }, maxTrimMm: { type: "number", default: 300 }, zTolMm: { type: "number", default: 30 },
                minAngleDeg: { type: "number", default: 10 },
                merge: { type: "boolean", default: true }, elbows: { type: "boolean", default: true },
                transitions: { type: "boolean", default: true }, tees: { type: "boolean", default: true },
                dryRun: { type: "boolean", default: false }, timeBudgetSec: { type: "number", default: 240 },
                excludePoints: { type: "array", items: { type: "array", items: { type: "number" } } },
                elbowFallbackSymbolIds: { type: "array", items: { type: "integer" }, description: "彎頭失敗時依序改用的備援彎頭族群（例如斜接彎頭）" },
            },
            required: ["category"],
        },
    },
    {
        name: "slope_pipe_networks",
        description: "重力排水管網加洩水坡度：依接頭追蹤經管件相連的水平管網，出口 = 最近的同系統立管（outletRadiusMm 內），否則最大管徑自由端；DN ≤ dnThresholdMm 用 slopeSmall（預設 0.02 = 1/50），其餘 slopeLarge（0.01 = 1/100）。最上游點保持原高程、往出口下降。刪除管件→重設管端→逐一重建管件（失敗只回滾該管件）。整批一次 Ctrl+Z。",
        inputSchema: {
            type: "object",
            properties: {
                systemTypeIds: { type: "array", items: { type: "integer" } }, commentContains: { type: "string" }, levelName: { type: "string" },
                slopeSmall: { type: "number", default: 0.02 }, slopeLarge: { type: "number", default: 0.01 }, dnThresholdMm: { type: "number", default: 75 },
                outletRadiusMm: { type: "number", default: 1500 }, skipSloped: { type: "boolean", default: true },
                dryRun: { type: "boolean", default: false }, timeBudgetSec: { type: "number", default: 240 },
            },
            required: ["systemTypeIds"],
        },
    },
    {
        name: "connect_risers",
        description: "立管與水平管連接：同系統相接的垂直管串成立管並統一 XY（stackXYTolMm 內，取中位數）；每個立管端點找同系統水平管自由端（maxGapMm、zTolMm），水平管延伸到立管軸心（側向偏移大於 maxSkewMm 時加短接管＋彎頭），立管端點高程改為水平管在軸心處高程；貫通點建三通、端點建彎頭；其餘立管段相接處直接連接。整批一次 Ctrl+Z。",
        inputSchema: {
            type: "object",
            properties: {
                systemTypeIds: { type: "array", items: { type: "integer" } }, commentContains: { type: "string" },
                maxGapMm: { type: "number", default: 1500 }, zTolMm: { type: "number", default: 1200 }, stackXYTolMm: { type: "number", default: 600 },
                maxSkewMm: { type: "number", default: 150 }, alignStacks: { type: "boolean", default: true }, joinRiserSegments: { type: "boolean", default: true },
                dryRun: { type: "boolean", default: false }, timeBudgetSec: { type: "number", default: 280 },
            },
            required: ["systemTypeIds"],
        },
    },
    {
        name: "place_on_level_plane",
        description: "以樓層參考面放置工作平面式族群（3D 落水頭、壁掛小便斗等；place_family_instances 會讓這類族群落在 Z=0）。items[{ typeId, x, y, z?（世界座標 mm，預設樓層高程）, levelName, rotation?（度）, comments? }]。單一交易。",
        inputSchema: { type: "object", properties: { items: { type: "array", items: { type: "object" } } }, required: ["items"] },
    },
    {
        name: "connect_fixtures",
        description: "器具未連接的管接頭接到最近的合適水平管：rules[{ familyContains, pipeSystemType: Sanitary|DomesticColdWater|DomesticHotWater, targetSystemTypeIds[] }]。排水找下方管、給水找上方管；垂直段＋水平支管（排水 sanitarySlope 往主管下降）＋打斷主管加三通。每接頭獨立交易。dryRun 只計數。",
        inputSchema: {
            type: "object",
            properties: {
                rules: { type: "array", items: { type: "object" } }, commentContains: { type: "string" },
                maxDistMm: { type: "number", default: 5000 }, maxDropMm: { type: "number", default: 3500 }, maxRiseMm: { type: "number", default: 6000 },
                sanitarySlope: { type: "number", default: 0.02 }, stubMm: { type: "number", default: 150 }, maxFixtures: { type: "integer" },
                dryRun: { type: "boolean", default: false }, timeBudgetSec: { type: "number", default: 280 },
            },
            required: ["rules"],
        },
    },
    {
        name: "adopt_mep_sizes",
        description: "預設管徑的管串採用相鄰標註管的管徑：預設管（Comments 含 defaultMarker，預設「預設」）的自由端與標註管的自由端共線相對、管徑不同時，沿直接相連或經彎頭相連的預設管擴展成管串，整串改為該標註管徑並更新 Comments。每串一個交易。dryRun 只計數。之後可再跑 connect_mep_fittings 合併或接管件。",
        inputSchema: {
            type: "object",
            properties: {
                levelName: { type: "string" }, systemTypeId: { type: "integer" }, defaultMarker: { type: "string" },
                maxGapMm: { type: "number", default: 1500 }, zTolMm: { type: "number", default: 30 }, dryRun: { type: "boolean", default: false },
            },
        },
    },
];
