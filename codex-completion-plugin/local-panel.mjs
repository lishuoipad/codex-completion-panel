import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { createServer } from "node:http";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";

const plugin = fileURLToPath(new URL("./server.mjs", import.meta.url));
const child = spawn(process.execPath, [plugin], {
  stdio: ["pipe", "pipe", "inherit"],
  windowsHide: true
});
const pending = new Map();
let nextId = 0;
let idle;
let server;
let closing = false;

function close(error) {
  if (closing) return;
  closing = true;
  if (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
  clearTimeout(idle);
  server?.close();
  server?.closeAllConnections();
  for (const waiter of pending.values()) {
    clearTimeout(waiter.timeout);
    waiter.reject(error ?? new Error("本机提醒入口已关闭。"));
  }
  pending.clear();
  if (child.exitCode === null && !child.killed) child.kill();
}

child.once("error", close);
child.once("exit", () => close(new Error("本机提醒插件已退出。")));
child.stdin.on("error", close);
process.once("SIGINT", () => close());
process.once("SIGTERM", () => close());

createInterface({ input: child.stdout }).on("line", (line) => {
  const response = JSON.parse(line);
  const waiter = pending.get(response.id);
  if (!waiter) return;
  pending.delete(response.id);
  clearTimeout(waiter.timeout);
  if (response.error) waiter.reject(new Error(response.error.message));
  else waiter.resolve(response.result);
});

function request(method, params) {
  return new Promise((resolve, reject) => {
    const id = ++nextId;
    const timeout = setTimeout(() => {
      pending.delete(id);
      reject(new Error("本机面板请求超时。"));
    }, 12000);
    pending.set(id, { resolve, reject, timeout });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n");
  });
}

const container = `<!doctype html>
<html lang="zh-CN">
<meta charset="utf-8"><meta name="viewport" content="width=device-width">
<title>完工提醒</title>
<style>body{margin:0}iframe{display:block;width:100%;height:100vh;border:0}</style>
<iframe id="panel" title="完工提醒" src="./panel"></iframe>
<script>
const frame = document.getElementById("panel").contentWindow;
window.addEventListener("message", async event => {
  if (event.source !== frame || event.origin !== location.origin) return;
  const {id, method, params} = event.data || {};
  if (id === undefined) return;
  const reply = data => frame.postMessage({jsonrpc:"2.0", id, ...data}, location.origin);
  if (method === "ui/initialize" || method === "ping") { reply({result:{}}); return; }
  if (method !== "tools/call") return;
  try {
    const response = await fetch("./rpc", {
      method:"POST", headers:{"Content-Type":"application/json"}, body:JSON.stringify(params)
    });
    const result = await response.json();
    if (response.ok) reply({result});
    else reply({error:{code:-32000, message:result.error}});
  } catch {
    reply({error:{code:-32000, message:"本机提醒面板连接中断。"}});
  }
});
</script>`;

const allowed = new Set(["completion_panel_state", "completion_panel_control"]);

function refreshLifetime() {
  clearTimeout(idle);
  idle = setTimeout(() => close(), 30 * 60 * 1000);
}

async function serve() {
  const { tools } = await request("tools/list");
  const openTool = tools.find((tool) => tool.name === "open_completion_panel");
  const resource = await request("resources/read", { uri: openTool._meta.ui.resourceUri });
  const panel = resource.contents[0].text;
  const entry = "/" + randomBytes(24).toString("base64url") + "/";
  let origin;

  server = createServer(async (req, res) => {
    res.setHeader("Cache-Control", "no-store");
    res.setHeader("Referrer-Policy", "no-referrer");
    res.setHeader("X-Content-Type-Options", "nosniff");
    res.setHeader("Content-Security-Policy", "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; connect-src 'self'; frame-src 'self'; frame-ancestors 'self'; form-action 'none'");
    if ("http://" + req.headers.host !== origin) {
      res.writeHead(404).end();
      return;
    }
    if (req.method === "GET" && (req.url === entry || req.url === entry + "panel")) {
      refreshLifetime();
      res.writeHead(200, { "Content-Type": "text/html; charset=utf-8" }).end(req.url === entry ? container : panel);
      return;
    }
    if (req.method !== "POST" || req.url !== entry + "rpc" || req.headers.origin !== origin ||
        req.headers["content-type"] !== "application/json") {
      res.writeHead(404).end();
      return;
    }

    let body = "";
    try {
      req.setEncoding("utf8");
      for await (const chunk of req) {
        body += chunk;
        if (Buffer.byteLength(body) > 8192) throw new Error("请求太长。");
      }
      const { name, arguments: args } = JSON.parse(body);
      if (!allowed.has(name)) throw new Error("本机面板不支持该操作。");
      refreshLifetime();
      const result = await request("tools/call", { name, arguments: args });
      res.writeHead(200, { "Content-Type": "application/json; charset=utf-8" }).end(JSON.stringify(result));
    } catch (error) {
      res.writeHead(400, { "Content-Type": "application/json; charset=utf-8" }).end(JSON.stringify({ error: error.message }));
    }
  });
  server.once("error", close);
  server.listen(0, "127.0.0.1", () => {
    origin = "http://127.0.0.1:" + server.address().port;
    refreshLifetime();
    console.log(origin + entry);
  });
}

try {
  await serve();
} catch (error) {
  close(error);
}
