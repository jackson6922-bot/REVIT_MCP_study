import { readFileSync, statSync } from "node:fs";
import { extname, isAbsolute } from "node:path";

/** 批次建模工具：清單欄位、每筆必填的數字與文字欄位、資料檔可帶的其他參數。 */
const BATCH_TOOLS: Record<string, { list: string; numbers: string[]; strings: string[]; extras: string[] }> = {
    create_floors_batch: { list: "floors", numbers: [], strings: ["levelName", "floorType"], extras: [] },
    create_walls_batch: { list: "walls", numbers: ["startX", "startY", "endX", "endY"], strings: ["levelName", "wallType"], extras: [] },
    create_beams_batch: { list: "beams", numbers: ["startX", "startY", "endX", "endY", "width", "depth"], strings: ["levelName"], extras: ["familyName", "familyPath"] },
};

const MAX_BYTES = 20 * 1024 * 1024;

const isPoint = (p: any) => Number.isFinite(p?.x) && Number.isFinite(p?.y);
const isLoop = (loop: any) => Array.isArray(loop) && loop.length >= 3 && loop.every(isPoint);

/**
 * 把 dataFile 指向的 JSON 展開成一般批次參數；其他工具原樣回傳。
 * 在送進 Revit 前檢查格式，錯誤訊息指出是第幾筆。明確傳入的 familyName / familyPath 優先於檔案內容。
 */
export function resolveBatchDataFile(toolName: string, args: Record<string, any>): Record<string, any> {
    const spec = Object.hasOwn(BATCH_TOOLS, toolName) ? BATCH_TOOLS[toolName] : undefined;
    if (!spec) return args;

    const { dataFile, ...rest } = args;
    if (dataFile === undefined) {
        if (!Array.isArray(rest[spec.list]) || rest[spec.list].length === 0) throw new Error(`請提供 ${spec.list} 或 dataFile`);
        return rest;
    }
    if (rest[spec.list] !== undefined) throw new Error(`${spec.list} 與 dataFile 只能擇一`);
    if (typeof dataFile !== "string" || !isAbsolute(dataFile) || extname(dataFile).toLowerCase() !== ".json")
        throw new Error("dataFile 必須是 .json 檔的絕對路徑");

    let data: any;
    try {
        if (statSync(dataFile).size > MAX_BYTES) throw new Error("檔案超過 20 MB");
        data = JSON.parse(readFileSync(dataFile, "utf8").replace(/^\uFEFF/, ""));
    } catch (error) {
        throw new Error(`無法讀取 dataFile ${dataFile}: ${error instanceof Error ? error.message : String(error)}`);
    }

    const items = data?.[spec.list];
    if (!Array.isArray(items) || items.length === 0) throw new Error(`dataFile 缺少非空的 ${spec.list} 陣列`);
    items.forEach((item: any, i: number) => {
        const bad = [
            ...spec.numbers.filter((k) => !Number.isFinite(item?.[k])),
            ...spec.strings.filter((k) => typeof item?.[k] !== "string" || item[k] === ""),
        ];
        if (spec.list === "floors") {
            if (!isLoop(item?.points)) bad.push("points");
            if (item?.holes !== undefined && !(Array.isArray(item.holes) && item.holes.every(isLoop))) bad.push("holes");
        }
        if (bad.length) throw new Error(`dataFile 的 ${spec.list} 第 ${i + 1} 筆欄位缺少或格式錯誤: ${bad.join(", ")}`);
    });

    const merged: Record<string, any> = { [spec.list]: items };
    for (const key of spec.extras) if (data[key] !== undefined) merged[key] = data[key];
    return { ...merged, ...rest };
}
