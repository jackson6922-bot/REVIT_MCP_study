import assert from "node:assert/strict";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { executeRevitTool, registerRevitTools } from "../build/tools/revit-tools.js";

const dir = mkdtempSync(join(tmpdir(), "batch-data-"));
const file = (name, data) => {
    const path = join(dir, name);
    writeFileSync(path, typeof data === "string" ? data : JSON.stringify(data), "utf8");
    return path;
};
let sent = [];
const client = { sendCommand: async (name, args) => { sent.push({ name, args }); return { success: true, data: {} }; } };
const rejects = async (tool, args, pattern) => {
    sent = [];
    await assert.rejects(executeRevitTool(tool, args, client), pattern);
    assert.equal(sent.length, 0, "錯誤的資料不可送進 Revit");
};

try {
    const beam = { startX: 0, startY: 0, endX: 1000, endY: 0, levelName: "2F", width: 400, depth: 700 };
    const loop = [{ x: 0, y: 0 }, { x: 1, y: 0 }, { x: 1, y: 1 }];
    const floor = { levelName: "2F", floorType: "RC15cm", points: loop, holes: [loop] };
    const wall = { startX: 0, startY: 0, endX: 1, endY: 0, levelName: "2F", wallType: "RC" };

    // 展開檔案（含 BOM 與中文），dataFile 不送往 Revit，明確參數優先
    const good = file("梁.json", "\uFEFF" + JSON.stringify({ familyName: "檔內", beams: [beam], other: 1 }));
    await executeRevitTool("create_beams_batch", { dataFile: good, familyName: "明確" }, client);
    assert.deepEqual(sent.pop(), { name: "create_beams_batch", args: { beams: [beam], familyName: "明確" } });
    await executeRevitTool("create_floors_batch", { dataFile: file("f.json", { floors: [floor] }) }, client);
    assert.deepEqual(sent.pop().args, { floors: [floor] });
    await executeRevitTool("create_walls_batch", { dataFile: file("w.json", { walls: [wall] }) }, client);
    assert.deepEqual(sent.pop().args, { walls: [wall] });

    // 原本直接傳清單的用法不變；其他工具不受影響
    await executeRevitTool("create_beams_batch", { familyName: "A", beams: [beam] }, client);
    assert.deepEqual(sent.pop().args, { familyName: "A", beams: [beam] });
    await executeRevitTool("get_all_levels", { dataFile: "x" }, client);
    assert.deepEqual(sent.pop().args, { dataFile: "x" });

    await rejects("create_beams_batch", {}, /beams 或 dataFile/);
    await rejects("create_beams_batch", { dataFile: good, beams: [beam] }, /擇一/);
    await rejects("create_beams_batch", { dataFile: "rel.json" }, /絕對路徑/);
    await rejects("create_beams_batch", { dataFile: join(dir, "none.json") }, /無法讀取/);
    await rejects("create_beams_batch", { dataFile: file("bad.json", "{") }, /無法讀取/);
    await rejects("create_walls_batch", { dataFile: good }, /walls 陣列/);
    await rejects("create_beams_batch", { dataFile: file("b2.json", { beams: [beam, { ...beam, depth: "700" }] }) }, /第 2 筆.*depth/);
    await rejects("create_floors_batch", { dataFile: file("f2.json", { floors: [{ ...floor, holes: [[{ x: 0 }]] }] }) }, /第 1 筆.*holes/);

    const tools = registerRevitTools();
    for (const name of ["create_floors_batch", "create_walls_batch", "create_beams_batch"])
        assert.ok(tools.find((t) => t.name === name)?.inputSchema.properties.dataFile, name);
    console.log("batch data file: OK");
} finally {
    rmSync(dir, { recursive: true, force: true });
}
