import { readFileSync } from "node:fs";
import { createInterface } from "node:readline";
import { desktop } from "./desktop.mjs";

const mimeType = "text/html;profile=mcp-app";
const manifest = JSON.parse(readFileSync(new URL("./plugin.json", import.meta.url), "utf8"));
const resourceUri = `ui://${manifest.name}/v${manifest.version}/dashboard.html`;
const previousResourceUris = [
  `ui://${manifest.name}/dashboard.html`,
  `ui://${manifest.name}/v1.0.2/dashboard.html`,
  `ui://${manifest.name}/v1.0.3/dashboard.html`
];
const panelOnly = { ui: { visibility: ["app"] } };
const commands = ["refresh", "select", "music", "volume", "loop", "preview", "silence", "start", "stop"];
const tools = [
  {
    name: "open_completion_panel",
    title: "完工提醒",
    description: "打开完工提醒侧栏，在本机选择对话和音乐。此工具只打开面板。",
    inputSchema: { type: "object", properties: {}, additionalProperties: false },
    annotations: { readOnlyHint: true, openWorldHint: false },
    _meta: {
      ui: { resourceUri },
      "openai/outputTemplate": resourceUri,
      "openai/ui": { entrypoints: [{ type: "thread" }] }
    }
  },
  {
    name: "completion_panel_state",
    title: "读取完工提醒状态",
    description: "供完工提醒面板读取本机对话和播放状态。",
    inputSchema: { type: "object", properties: {}, additionalProperties: false },
    annotations: { readOnlyHint: true, openWorldHint: false },
    _meta: panelOnly
  },
  {
    name: "completion_panel_control",
    title: "控制完工提醒",
    description: "执行面板中用户明确选择的本机提醒操作。",
    inputSchema: {
      type: "object",
      properties: {
        method: { type: "string", enum: commands },
        id: { type: "string", maxLength: 128 },
        selected: { type: "boolean" },
        value: { type: "number", minimum: 0, maximum: 100 },
        enabled: { type: "boolean" }
      },
      required: ["method"],
      additionalProperties: false
    },
    annotations: { destructiveHint: false, openWorldHint: false },
    _meta: panelOnly
  }
];
const resource = { uri: resourceUri, name: "完工提醒", mimeType };

async function dispatch(method, params = {}) {
  switch (method) {
    case "initialize":
      return {
        protocolVersion: params.protocolVersion ?? "2025-11-25",
        capabilities: { tools: {}, resources: {} },
        serverInfo: { name: manifest.name, version: manifest.version }
      };
    case "ping": return {};
    case "tools/list": return { tools };
    case "resources/list": return { resources: [resource] };
    case "resources/templates/list": return { resourceTemplates: [] };
    case "prompts/list": return { prompts: [] };
    case "resources/read":
      if (params.uri !== resourceUri && !previousResourceUris.includes(params.uri)) throw rpcError(-32002, "Resource not found");
      return { contents: [{ ...resource, uri: params.uri, text: panelHtml(), _meta: { ui: { prefersBorder: false } } }] };
    case "tools/call": return call(params.name, params.arguments);
    default: throw rpcError(-32601, "Method not found");
  }
}

async function call(name, args = {}) {
  if (name === "open_completion_panel") {
    return textResult("完工提醒面板已提供给客户端。");
  }
  if (name !== "completion_panel_state" && name !== "completion_panel_control") {
    throw rpcError(-32602, "Unknown tool");
  }
  try {
    const request = name === "completion_panel_state" ? { method: "state" } : validateCommand(args);
    const reply = await desktop(request);
    return {
      ...textResult(reply.error ?? "本机完工提醒已刷新。"),
      ...(reply.error ? { isError: true } : {}),
      _meta: { snapshot: reply.snapshot, error: reply.error }
    };
  } catch (error) {
    return { ...textResult(error.message), isError: true, _meta: { error: error.message } };
  }
}

function validateCommand(args) {
  const { method, id, selected, value, enabled } = args ?? {};
  if (!commands.includes(method)) throw new Error("这个操作目前不可用。");
  if (method === "select" && (typeof id !== "string" || id.length > 128 || typeof selected !== "boolean")) {
    throw new Error("对话选择参数无效。");
  }
  if (method === "volume" && (!Number.isFinite(value) || value < 0 || value > 100)) {
    throw new Error("音量必须在 0 到 100 之间。");
  }
  if (method === "loop" && typeof enabled !== "boolean") throw new Error("循环设置无效。");
  return { method, id, selected, value, enabled };
}

function panelHtml() {
  const read = name => readFileSync(new URL("./ui/" + name, import.meta.url), "utf8");
  const art = readFileSync(new URL("./ui/Vinyl-Amber.jpg", import.meta.url)).toString("base64");
  return read("panel.html")
    .replace("{{panelVersion}}", manifest.version)
    .replace("/* stylesheet */", () => read("panel.css"))
    .replace("/* script */", () => read("panel.js").replace(/<\/script/gi, "<\\/script"))
    .replace("{{vinyl}}", "data:image/jpeg;base64," + art);
}

function textResult(text) {
  return { content: [{ type: "text", text }] };
}

function rpcError(code, message) {
  return Object.assign(new Error(message), { code });
}

const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
input.on("line", async line => {
  let message;
  try {
    message = JSON.parse(line);
  } catch {
    return write({ id: null, error: { code: -32700, message: "Parse error" } });
  }
  if (message?.id === undefined) return;
  try {
    write({ id: message.id, result: await dispatch(message.method, message.params) });
  } catch (error) {
    write({ id: message.id, error: { code: error.code ?? -32603, message: error.message } });
  }
});

function write(message) {
  process.stdout.write(JSON.stringify({ jsonrpc: "2.0", ...message }) + "\n");
}
