import { Tool } from "@modelcontextprotocol/sdk/types.js";

/** Toposolid 依樓板底面投影範圍進行整地。 */
export const gradingTools: Tool[] = [
    {
        name: "grade_toposolid_to_floors",
        description: "依指定樓板底面的水平投影範圍整平 Toposolid；本次僅支援 footprint_only 模式。",
        inputSchema: {
            type: "object",
            properties: {
                toposolidId: {
                    type: "integer",
                    description: "要整地的 Toposolid 元素 ID",
                },
                floorIds: {
                    type: "array",
                    minItems: 1,
                    items: { type: "integer" },
                    description: "作為整地範圍來源的樓板元素 ID；至少提供一筆",
                },
                mode: {
                    type: "string",
                    enum: ["footprint_only"],
                    default: "footprint_only",
                    description: "整地模式；本次只接受 footprint_only",
                },
                targetFace: {
                    type: "string",
                    enum: ["bottom"],
                    default: "bottom",
                    description: "樓板目標面；本次只接受 bottom",
                },
                allowPhaseSetup: {
                    type: "boolean",
                    default: true,
                    description:
                        "是否自動設定整地所需階段（預設 true）：原地形會改為較早階段建立、於目前階段拆除，設計副本建立於目前階段——與 Revit 原生整地行為一致。設為 false 時不修改階段，僅回報所需變更。",
                },
                updateExisting: {
                    type: "boolean",
                    enum: [false],
                    default: false,
                    description: "是否更新既有整地結果；本次只接受 false",
                },
            },
            required: ["toposolidId", "floorIds"],
        },
    },
    {
        name: "edit_floor_shape",
        description: "樓板形狀編輯（Revit『加點』『修改子元素』）：以 SlabShapeEditor 在樓板範圍內於指定點位加點並設定絕對高程；既有邊界頂點以指定點反距離加權（IDW）內插高程。points 的 z 為絕對高程 mm（模型座標，GL 樓層高程 0 時即相對 GL）。回傳每個頂點的最終高程與指定點最大誤差。可 Ctrl+Z。",
        inputSchema: {
            type: "object",
            properties: {
                floorId: { type: "integer", description: "樓板元素 ID" },
                points: { type: "array", items: { type: "object", properties: { x: { type: "number" }, y: { type: "number" }, z: { type: "number" } }, required: ["x", "y", "z"] }, description: "高程點 [{x,y,z}]（mm）" },
                boundary: { type: "string", enum: ["idw", "none"], default: "idw", description: "既有頂點（邊界角點）高程：idw 內插或不改" },
                idwK: { type: "integer", default: 6 },
                idwPower: { type: "number", default: 2 },
                insideOnly: { type: "boolean", default: true, description: "只加樓板外框內的點" },
                reset: { type: "boolean", default: false, description: "先重設形狀（清除既有加點與修改）" },
                dryRun: { type: "boolean", default: false },
            },
            required: ["floorId", "points"],
        },
    },
];
