import { Tool } from "@modelcontextprotocol/sdk/types.js";

export const sheetTools: Tool[] = [
    {
        name: "get_floor_loops",
        description: "樓板草圖輪廓（弧線細分）與形狀頂點",
        inputSchema: { type: "object", properties: { floorIds: { type: "array", items: { type: "number" } } } },
    },
    {
        name: "get_toposolid_mesh",
        description: "地形（Toposolid）控制點與頂面三角網",
        inputSchema: { type: "object", properties: { id: { type: "number" } }, required: ["id"] },
    },
    {
        name: "regrade_toposolid",
        description: "地形控制點重整坡：set 既有點新高程、add 新增點（mm 絕對高程），整組成敗，預設 dryRun",
        inputSchema: { type: "object", properties: { id: { type: "number" }, set: { type: "array", items: { type: "array", items: { type: "number" } } }, add: { type: "array", items: { type: "array", items: { type: "number" } } }, dryRun: { type: "boolean" } }, required: ["id"] },
    },
    {
        name: "build_graded_floors",
        description: "建立單一樓板並逐點整坡（邊界與內部高程點），可同時刪除被取代的樓板；整組成敗，預設 dryRun",
        inputSchema: { type: "object", properties: { items: { type: "array", items: { type: "object" } }, dryRun: { type: "boolean" } } },
    },
    {
        name: "subtract_floors",
        description: "樓板平面相減（依草圖輪廓）：items [{id, cutters}]，預設 dryRun 只回報重疊面積",
        inputSchema: { type: "object", properties: { items: { type: "array", items: { type: "object" } }, dryRun: { type: "boolean" }, minPieceM2: { type: "number" } } },
    },
    {
        name: "repair_batch",
        description: "模型修補：groups:[{name,ops:[...]}]，每組整組成敗，錯誤自動回滾，未列入刪除清單的門窗牆消失即回滾。op: set_wall_curve/create_wall/place_door/move/change_type/flip/set/delete/join/unjoin/list_stairs_types/create_stairs/railing_info/reset_railing。railing_info {ids}：欄杆宿主、是否預設路徑、路徑端點（mm）；reset_railing {id}：樓梯／坡道欄杆重設回系統預設路徑。create_stairs（mm）：{baseLevel, topLevel, type?, risers?, tread?, runs:[{start:[x,y], end:[x,y], width?, z?, justify?}], landings?:[{auto:[i,j]}|{loop:[[x,y],...], z}], railingType?, comments?}，回傳各梯段級數與高程。預設 dryRun。",
        inputSchema: { type: "object", properties: { groups: { type: "array", items: { type: "object" } }, dryRun: { type: "boolean" } } },
    },
    {
        name: "steel_tools",
        description: "鋼構細部元件（Advance Steel）。op=inspect {ids}：板/銲道/螺栓/構材幾何（mm）與相連物件；op=create_bolts {connectIds, center[mm], xDir, yDir, nx, ny, dx, dy, wx, wy, diameter, grade, standard, location:site|shop}；op=connection_info {ids}；op=create_connection {ids:[主,次], typeName, deleteIds}；op=set_sub_params {id, sets:[{sub,param,value,kind}]}。預設 dryRun",
        inputSchema: { type: "object", properties: { op: { type: "string" }, ids: { type: "array", items: { type: "number" } }, connectIds: { type: "array", items: { type: "number" } }, center: { type: "array", items: { type: "number" } }, xDir: { type: "array", items: { type: "number" } }, yDir: { type: "array", items: { type: "number" } }, nx: { type: "number" }, ny: { type: "number" }, dx: { type: "number" }, dy: { type: "number" }, wx: { type: "number" }, wy: { type: "number" }, diameter: { type: "number" }, grade: { type: "string" }, standard: { type: "string" }, location: { type: "string" }, typeName: { type: "string" }, deleteIds: { type: "array", items: { type: "number" } }, id: { type: "number" }, sets: { type: "array", items: { type: "object" } }, withParams: { type: "boolean" }, dryRun: { type: "boolean" } } },
    },
    {
        name: "get_warnings_full",
        description: "完整警告配對（不截斷元素 ID）",
        inputSchema: { type: "object", properties: { contains: { type: "string" } } },
    },
    {
        name: "get_walls_full",
        description: "牆完整資料（定位線、實際外框高程、翻面、內嵌與附掛元件）",
        inputSchema: { type: "object", properties: { elementIds: { type: "array", items: { type: "number" } } } },
    },
    {
        name: "curtain_mullions",
        description: "帷幕豎框：list/import/duplicate/set_wall_types/count/dump/add_on_grids。寫入類 action（import/duplicate/set_wall_types/add_on_grids）預設直接寫入，dryRun:true 只預覽後回滾。import 會略過目前文件已有的同名類型（列在 skipped）",
        inputSchema: { type: "object", properties: { action: { type: "string" }, sourcePath: { type: "string" }, items: { type: "array", items: { type: "object" } }, wallTypeId: { type: "number" }, wallIds: { type: "array", items: { type: "number" } }, typeId: { type: "number" }, dryRun: { type: "boolean" } } },
    },
    {
        name: "get_all_sheets",
        description: "取得專案中所有的圖紙清單，包含 ID、編號與名稱。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "get_titleblocks",
        description: "取得專案中所有可用的圖框（Title Blocks）類型。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "create_sheets",
        description: "依據指定的清單批次建立空的圖紙。",
        inputSchema: {
            type: "object",
            properties: {
                titleBlockId: { type: "number", description: "圖框類型的 Element ID" },
                sheets: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            number: { type: "string", description: "圖紙編號（如 A101）" },
                            name: { type: "string", description: "圖紙名稱（如 一樓平面圖）" },
                        },
                        required: ["number", "name"],
                    },
                    description: "要建立的圖紙清單",
                },
            },
            required: ["titleBlockId", "sheets"],
        },
    },
    {
        name: "auto_renumber_sheets",
        description: "自動掃描專案中所有帶有 -1 後綴的圖紙（例如 ARB-D0417-1），並將其合併至主序列中（變成 ARB-D0418），後續編號會自動順延。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "place_views_on_sheets",
        description: "批次把視圖（平面、立面、剖面、圖例、草圖、3D）與明細表放到圖紙上（明細表建立 ScheduleSheetInstance，其餘建立 Viewport）。每筆以 sheetNumber/sheetId 指定圖紙、viewName/viewId 指定視圖；x/y 為圖紙座標（mm，視埠中心），省略時在圖框範圍內依格狀自動排版；scale 可在放置前設定視圖比例（例如 200 = 1:200）。已放在其他圖紙的非圖例視圖會回報失敗。",
        inputSchema: {
            type: "object",
            properties: {
                placements: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            sheetNumber: { type: "string", description: "圖紙編號" },
                            sheetId: { type: "number", description: "圖紙 Element ID（與 sheetNumber 二擇一）" },
                            viewName: { type: "string", description: "視圖或明細表名稱" },
                            viewId: { type: "number", description: "視圖 Element ID（與 viewName 二擇一）" },
                            x: { type: "number", description: "圖紙座標 X（mm，選填）" },
                            y: { type: "number", description: "圖紙座標 Y（mm，選填）" },
                            scale: { type: "number", description: "放置前設定的視圖比例分母（選填）" },
                        },
                    },
                    description: "放置清單",
                },
                dryRun: { type: "boolean", description: "試跑後回滾（預設 false）" },
            },
            required: ["placements"],
        },
    },
    {
        name: "create_sheet_list_schedule",
        description: "建立圖紙清單（Sheet List）明細表，依名稱加入欄位（預設 Sheet Number、Sheet Name）並以第一欄排序。用於產出與圖說索引一致的圖說明細表。",
        inputSchema: {
            type: "object",
            properties: {
                name: { type: "string", description: "明細表名稱" },
                fields: { type: "array", items: { type: "string" }, description: "欄位名稱（顯示名稱）" },
            },
        },
    },
    {
        name: "load_family_file",
        description: "載入族群 RFA 檔到專案。typeNames 指定時只載入這些類型（適用含類型目錄 .txt 的族群，例如 M_W-寬法蘭）。回傳族群與類型 ID。",
        inputSchema: { type: "object", properties: { path: { type: "string" }, typeNames: { type: "array", items: { type: "string" } } }, required: ["path"] },
    },
    {
        name: "duplicate_family_symbol",
        description: "複製族群類型並設定類型參數。items: [{ symbolId, newName, parameters: { 參數名: 值 } }]；長度參數以 mm 輸入，其餘數值為內部單位，字串直接寫入。同名類型已存在時直接改參數。",
        inputSchema: { type: "object", properties: { items: { type: "array", items: { type: "object" } } }, required: ["items"] },
    },
    {
        name: "create_structural_beams",
        description: "依座標建立結構梁。beams: [{ typeId, levelName, start:[x,y,z], end:[x,y,z]（mm 世界座標，線位於梁頂）, disallowJoins?, comments? }]。",
        inputSchema: { type: "object", properties: { beams: { type: "array", items: { type: "object" } } }, required: ["beams"] },
    },
    {
        name: "create_floor_with_openings",
        description: "建立含開口的樓板。floors: [{ loops: [[[x,y],...]外框, [[x,y],...]開口...]（mm）, levelName, typeId|typeName, offsetMm?, structural?, comments? }]。",
        inputSchema: { type: "object", properties: { floors: { type: "array", items: { type: "object" } } }, required: ["floors"] },
    },
    {
        name: "join_geometry_batch",
        description: "批次幾何接合：categoriesA（預設 Floors）每個元素與實體相交的 categoriesB（預設 StructuralFraming）元素接合；cutter 'B'（預設，B 切 A）或 'A'。可用 levelNames 或 elementIds 限定 A。dryRun 只計數。",
        inputSchema: { type: "object", properties: { categoriesA: { type: "array", items: { type: "string" } }, categoriesB: { type: "array", items: { type: "string" } }, levelNames: { type: "array", items: { type: "string" } }, elementIds: { type: "array", items: { type: "number" } }, cutter: { type: "string" }, dryRun: { type: "boolean" }, maxPairs: { type: "number" } } },
    },
    {
        name: "create_ceiling_plans",
        description: "建立天花板平面視圖。typeName 為天花板平面視圖類型名稱（不存在時由既有 CeilingPlan 類型複製建立），views: [{ levelName, viewName }]，scale 比例分母。",
        inputSchema: { type: "object", properties: { typeName: { type: "string" }, views: { type: "array", items: { type: "object" } }, scale: { type: "number" } } },
    },
    {
        name: "modify_schedule_definition",
        description: "修改明細表：itemize=false 依群組彙總、groupBy 欄位名稱排序群組、addCount 加入數量欄（countHeading 欄名）、addFields/removeFields、grandTotal、newName。scheduleId 或 scheduleName。",
        inputSchema: { type: "object", properties: { scheduleId: { type: "number" }, scheduleName: { type: "string" }, itemize: { type: "boolean" }, groupBy: { type: "array", items: { type: "string" } }, addCount: { type: "boolean" }, countHeading: { type: "string" }, addFields: { type: "array", items: { type: "string" } }, removeFields: { type: "array", items: { type: "string" } }, grandTotal: { type: "boolean" }, newName: { type: "string" } } },
    },
    {
        name: "place_hosted_family",
        description: "放置以牆為主體的族群（如鋼筋籠梯）。placements: [{ typeId, x, y, z（mm 世界座標）, levelName, hostWallId?（省略時取該樓層 1.5 m 內最近基本牆）, parameters?, comments? }]；族群朝向點所在側。",
        inputSchema: { type: "object", properties: { placements: { type: "array", items: { type: "object" } } }, required: ["placements"] },
    },
    {
        name: "list_family_symbols_ex",
        description: "列出族群類型（category：Specialty Equipment / Generic Models / Doors / Windows / StructuralFraming…；familyName 部分比對）。",
        inputSchema: { type: "object", properties: { category: { type: "string" }, familyName: { type: "string" } } },
    },
    {
        name: "get_viewport_map",
        description: "取得專案中所有視埠（Viewport）與圖紙（Sheet）的對應關係。可用於查詢特定視圖被放置在哪張圖紙上。",
        inputSchema: { type: "object", properties: {} },
    },
    {
        name: "get_sheet_viewport_details",
        description: "取得指定圖紙上所有視埠的詳細資訊，包含中心點座標、邊界框（MinX/MinY/MaxX/MaxY）、寬度與高度（mm）。若不指定 sheetId，則使用當前作用視圖（必須是圖紙）。",
        inputSchema: {
            type: "object",
            properties: {
                sheetId: { type: "number", description: "圖紙的 Element ID（選填，不指定則使用當前作用圖紙）" },
            },
        },
    },
    {
        name: "arrange_viewports_on_sheet",
        description: "依指定順序排列圖紙上的視埠（僅限 DraftingView）。支援水平或垂直排列，邊緣對齊（edge-to-edge）。第一個視埠的位置作為錨點。可用 viewNames（view 名稱陣列）或 viewportIds（視埠 ID 陣列）指定順序，二擇一。",
        inputSchema: {
            type: "object",
            properties: {
                viewNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "依排列順序的 view 名稱陣列（與 viewportIds 二擇一）。工具會在圖紙上查找對應的 DraftingView viewport。",
                },
                viewportIds: {
                    type: "array",
                    items: { type: "number" },
                    description: "依排列順序的視埠 ID 陣列（與 viewNames 二擇一）",
                },
                direction: {
                    type: "string",
                    enum: ["horizontal", "vertical"],
                    description: "排列方向：horizontal（水平，預設）或 vertical（垂直）",
                },
                gapMm: {
                    type: "number",
                    description: "視埠之間的間距（mm），預設 0（邊緣對齊）",
                },
                alignY: {
                    type: "string",
                    enum: ["top", "center", "bottom"],
                    description: "垂直對齊方式（水平排列時有效）：top / center（預設）/ bottom",
                },
                sheetId: {
                    type: "number",
                    description: "圖紙的 Element ID（選填，不指定則使用當前作用圖紙）",
                },
            },
        },
    },
    {
        name: "scale_drafting_view_width",
        description: "縮放圖紙上所有 DraftingView 中表格的寬度（僅 X 軸），高度不變。以每個 view 的左邊緣為錨點，將所有 DetailCurve 和 TextNote 的 X 座標按比例縮放。",
        inputSchema: {
            type: "object",
            properties: {
                scaleFactor: {
                    type: "number",
                    description: "寬度縮放比例（例如 0.9 表示縮小到 90%，1.1 表示放大到 110%）。預設 0.9",
                },
                viewNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "只處理指定名稱的 DraftingView（選填，不指定則處理圖紙上所有 DraftingView）",
                },
                sheetId: {
                    type: "number",
                    description: "圖紙的 Element ID（選填，不指定則使用當前作用圖紙）",
                },
            },
        },
    },
    {
        name: "scale_drafting_view_height",
        description: "縮放圖紙上所有 DraftingView 中表格的行高（僅 Y 軸），寬度不變。以每個 view 的上邊緣為錨點，將所有 DetailCurve 和 TextNote 的 Y 座標按比例縮放。",
        inputSchema: {
            type: "object",
            properties: {
                scaleFactor: {
                    type: "number",
                    description: "行高縮放比例（例如 1.1 表示放大到 110%，0.9 表示縮小到 90%）。預設 1.1",
                },
                viewNames: {
                    type: "array",
                    items: { type: "string" },
                    description: "只處理指定名稱的 DraftingView（選填，不指定則處理圖紙上所有 DraftingView）",
                },
                sheetId: {
                    type: "number",
                    description: "圖紙的 Element ID（選填，不指定則使用當前作用圖紙）",
                },
            },
        },
    },
];
