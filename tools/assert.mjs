// 断言纪律（FR-QA-03，规格 §4.F）：任何断言失败 → 进程退出码非 0。
// 用法：
//   import { ck, exitIfFailed } from "./assert.mjs";
//   ck(cond, "说明文字");        // 打印 ✓/✗，失败计数
//   exitIfFailed("脚本名");       // 结束前调用：有失败 → exit(1)
// 禁止 continue-on-error 式的「失败也绿」。观测型打印（不判定）继续用 console.log。
let fails = 0;
export function ck(ok, msg) {
  console.log((ok ? "✓ " : "✗ ") + msg);
  if (!ok) fails++;
  return ok;
}
export function exitIfFailed(label) {
  if (fails > 0) {
    console.error((label || "回归") + ": " + fails + " 项断言失败");
    process.exit(1);
  }
  console.log((label || "回归") + ": 断言全部通过");
}
