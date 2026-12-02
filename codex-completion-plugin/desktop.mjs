import { spawn } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { createConnection } from "node:net";
import { userInfo } from "node:os";
import { dirname, join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const root = dirname(fileURLToPath(import.meta.url));
const settingsFile = join(root, "launch.json");
const settings = existsSync(settingsFile) ? JSON.parse(readFileSync(settingsFile, "utf8")) : {};
const packagedExecutable = join(root, "bin", "CodexCompletionPanel.exe");
const executable = settings.executable && existsSync(settings.executable) ? resolve(settings.executable) : packagedExecutable;
const identity = (userInfo().username + "|" + dirname(executable)).toLowerCase();
const pipeName = "\\\\.\\pipe\\CodexCompletionPanel." + createHash("sha256").update(identity).digest("hex").slice(0, 20);
let launching;

export async function desktop(request) {
  if (process.platform !== "win32") {
    throw new Error("请在本机 Windows Codex 对话中打开完工提醒。");
  }
  try {
    return await exchange(request);
  } catch (error) {
    if (!error.disconnected) throw error;
  }

  launching ??= launchAndWait().finally(() => { launching = undefined; });
  await launching;
  return exchange(request);
}

async function launchAndWait() {
  if (!existsSync(executable)) throw new Error("找不到 Windows 完工提醒程序，请重新安装本机插件。");
  await new Promise((resolve, reject) => {
    const child = spawn(executable, ["--embedded-host"], {
      cwd: dirname(executable), detached: true, stdio: "ignore"
    });
    child.once("error", () => reject(new Error("无法启动本机提醒程序。")));
    child.once("spawn", () => { child.unref(); resolve(); });
  });
  for (let attempt = 0; attempt < 35; attempt++) {
    try {
      await exchange({ method: "state" });
      return;
    } catch (error) {
      if (!error.disconnected) throw error;
    }
    await delay(130);
  }
  throw new Error("本机提醒程序暂时无法连接。请检查已打开的完工提醒版本，再刷新。");
}

function exchange(request) {
  return new Promise((resolve, reject) => {
    const connection = createConnection(pipeName);
    let connected = false;
    let buffer = "";
    const timeout = setTimeout(() => finish(new Error("本机提醒程序响应超时。")), 8000);
    connection.setEncoding("utf8");
    connection.once("connect", () => {
      connected = true;
      connection.write(JSON.stringify(request) + "\n");
    });
    connection.on("data", chunk => {
      buffer += chunk;
      if (buffer.length > 4 * 1024 * 1024) {
        finish(new Error("本机对话列表超过可读取范围。"));
        return;
      }
      const end = buffer.indexOf("\n");
      if (end < 0) return;
      try {
        finish(null, JSON.parse(buffer.slice(0, end)));
      } catch {
        finish(new Error("本机提醒程序返回了无效数据。"));
      }
    });
    connection.once("error", () => finish(new Error("无法连接本机提醒程序。")));
    connection.once("end", () => finish(new Error("本机提醒程序已断开。")));

    function finish(error, value) {
      clearTimeout(timeout);
      connection.destroy();
      if (error) {
        error.disconnected = !connected;
        reject(error);
      } else {
        resolve(value);
      }
    }
  });
}
