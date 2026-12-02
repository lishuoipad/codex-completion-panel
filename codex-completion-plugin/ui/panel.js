const byId = id => document.getElementById(id);
const controls = Object.fromEntries(
  ["monitorToggle", "monitorStatus", "refresh", "search", "onlySelected", "onlyRunning", "showSideChats",
    "chatList", "emptyChats", "chooseMusic", "preview", "stopMusic", "volume", "volumeValue",
    "loop", "musicName", "audioState", "activity", "emptyActivity", "feedback"]
    .map(id => [id, byId(id)])
);
const host = window.parent;
const masthead = document.querySelector(".masthead");
const panelVersion = document.documentElement.dataset.panelVersion;
const timeFormat = new Intl.DateTimeFormat(undefined, {
  hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23"
});
const pending = new Map();
let nextId = 0;
let origin = "*";
let invoke;
let snapshot;
let sourceError = "";
let mutating = false;
let refreshing = false;
let pendingSelection;
let polling = false;
let closed = false;
let timer;
let sequence = 0;
let applied = 0;
let chatKey = "";
let activityKey = "";

function send(message) {
  host.postMessage({ jsonrpc: "2.0", ...message }, origin);
}

function request(method, params, timeout = 15000) {
  return new Promise((resolve, reject) => {
    const id = "completion-panel:" + ++nextId;
    const deadline = setTimeout(() => {
      pending.delete(id);
      reject(new Error("面板连接超时，请刷新。"));
    }, timeout);
    pending.set(id, { resolve, reject, deadline });
    send({ id, method, params });
  });
}

window.addEventListener("message", event => {
  if (event.source !== host || (origin !== "*" && event.origin !== origin)) return;
  const message = event.data;
  if (!message || message.jsonrpc !== "2.0") return;
  const waiting = pending.get(message.id);
  if (waiting && ("result" in message || "error" in message)) {
    pending.delete(message.id);
    clearTimeout(waiting.deadline);
    if (event.origin && event.origin !== "null") origin = event.origin;
    if (message.error) waiting.reject(new Error(message.error.message || "面板请求失败。"));
    else waiting.resolve(message.result);
  } else if (message.method === "ui/resource-teardown" && message.id !== undefined) {
    close();
    send({ id: message.id, result: {} });
  } else if (message.method === "ping" && message.id !== undefined) {
    send({ id: message.id, result: {} });
  }
});

async function connect() {
  if (host === window) throw new Error("请在 Codex 的完工提醒侧栏中打开。");
  try {
    await request("ui/initialize", {
      appInfo: { name: "codex-completion-panel", version: panelVersion },
      appCapabilities: {},
      protocolVersion: "2026-01-26"
    }, 2400);
    send({ method: "ui/notifications/initialized" });
    invoke = (name, args) => request("tools/call", { name, arguments: args });
    const size = new ResizeObserver(entries => {
      const { width, height } = entries[0].contentRect;
      if (!closed) send({ method: "ui/notifications/size-changed", params: { width: Math.ceil(width), height: Math.ceil(height) } });
    });
    size.observe(document.body);
  } catch (error) {
    if (typeof window.openai?.callTool !== "function") throw error;
    invoke = (name, args) => window.openai.callTool(name, args);
  }
}

async function update(method, values = {}) {
  const read = method === "state";
  if (closed || !invoke || mutating || (read && polling)) return;
  if (read) polling = true;
  else {
    mutating = true;
    refreshing = method === "refresh";
    pendingSelection = method === "select" ? values : undefined;
  }
  const current = ++sequence;
  render();
  try {
    const result = await invoke(read ? "completion_panel_state" : "completion_panel_control",
      read ? {} : { method, ...values });
    if (current < applied) return;
    applied = current;
    if (result._meta?.snapshot) snapshot = result._meta.snapshot;
    sourceError = result._meta?.error || (result.isError ? result.content?.[0]?.text : "") || "";
    if (!result._meta?.snapshot && !sourceError && (pendingSelection || !snapshot)) {
      sourceError = pendingSelection ? "未收到勾选结果，请刷新后再试。" : "没有收到本机状态，请刷新。";
    }
  } catch (error) {
    if (current >= applied) sourceError = error.message;
  } finally {
    if (read) polling = false;
    else {
      mutating = false;
      refreshing = false;
      pendingSelection = undefined;
    }
    render();
  }
}

function render() {
  const state = snapshot;
  const locked = !state?.ready || state.starting || mutating;
  const on = Boolean(state?.monitoring);
  masthead.classList.toggle("on", on);
  controls.monitorToggle.textContent = on ? "停止监控" : "开始监控";
  controls.monitorToggle.disabled = mutating || !state || state.starting || (!on && !state.canStart);
  controls.refresh.disabled = mutating;
  controls.refresh.textContent = refreshing ? "刷新中…" : "↻ 刷新";
  controls.chooseMusic.disabled = !state || mutating || state.pickingMusic;
  controls.preview.disabled = !state?.hasMusic || mutating;
  controls.stopMusic.disabled = !state?.playing || mutating;
  controls.loop.disabled = !state || mutating;
  controls.volume.disabled = !state || mutating;
  controls.musicName.textContent = state?.musicName || "还未选择音乐";
  controls.musicName.title = controls.musicName.textContent;
  controls.audioState.textContent = state?.pickingMusic ? "请在 Windows 窗口中选择文件" : state?.audioStatus || "";
  controls.audioState.hidden = !controls.audioState.textContent;
  controls.audioState.title = controls.audioState.textContent;
  if (document.activeElement !== controls.volume) controls.volume.value = state?.volume ?? 70;
  controls.volumeValue.textContent = Math.round(Number(controls.volume.value)) + "%";
  controls.loop.checked = Boolean(state?.loop);
  const error = sourceError || state?.sourceError;
  controls.feedback.classList.toggle("error", Boolean(error));
  const lastUpdate = state?.catalogUpdatedAt
    ? "对话更新于 " + timeFormat.format(new Date(state.catalogUpdatedAt))
    : "";
  controls.feedback.textContent = error || (!state?.ready ? "正在连接本机提醒程序…" :
    [lastUpdate, on ? "关闭侧栏后仍会继续监控。" : "", "v" + panelVersion].filter(Boolean).join(" · "));
  const hiddenSelected = renderChats(state?.chats ?? [], locked, Boolean(state?.ready));
  const status = state?.monitorStatus || "正在连接本机";
  const monitorStatus = hiddenSelected ? status + " · " + hiddenSelected + " 个被筛选隐藏" : status;
  const statusLabel = controls.monitorStatus.lastElementChild;
  if (statusLabel.textContent !== monitorStatus) statusLabel.textContent = monitorStatus;
  renderActivity(state?.activity ?? [], on);
}

function renderChats(chats, locked, ready) {
  const term = controls.search.value.trim().toLocaleLowerCase();
  const filtered = chats.filter(row =>
    (!controls.onlySelected.checked || row.selected) &&
    (!controls.onlyRunning.checked || row.running) &&
    (controls.showSideChats.checked || !row.isSideChat) &&
    (!term || [row.title, row.projectLine, row.id].some(value => value.toLocaleLowerCase().includes(term)))
  );
  const key = JSON.stringify([locked, filtered, pendingSelection]);
  if (key !== chatKey) {
    chatKey = key;
    const list = controls.chatList;
    const visible = new Set(filtered.map(row => row.id));
    const retained = new Map();
    for (const label of Array.from(list.children)) {
      if (visible.has(label.dataset.chatId)) retained.set(label.dataset.chatId, label);
      else label.remove();
    }
    for (const [index, row] of filtered.entries()) {
      const label = retained.get(row.id) || createChatRow(row.id);
      const [check, copy, badge] = label.children;
      const [title, project] = copy.children;
      check.checked = pendingSelection?.id === row.id ? pendingSelection.selected : row.selected;
      check.disabled = locked;
      check.setAttribute("aria-label", row.title);
      title.textContent = row.title;
      title.title = row.title;
      project.textContent = row.projectLine;
      const tone = row.running ? " running" : row.status === "回合失败" ? " failed" : row.status === "目标受阻" ? " blocked" : "";
      badge.className = "badge" + tone;
      badge.textContent = row.status;
      if (list.children[index] !== label) list.insertBefore(label, list.children[index] || null);
    }
  }
  controls.emptyChats.hidden = filtered.length > 0;
  controls.emptyChats.textContent = ready
    ? chats.length ? "没有符合条件的对话" : "暂无本机对话"
    : sourceError ? "本机对话暂时无法读取" : "正在读取本机对话…";
  return chats.filter(row => row.selected).length - filtered.filter(row => row.selected).length;
}

function createChatRow(id) {
  const label = element("label", "chat-row");
  const check = document.createElement("input");
  const copy = element("span", "chat-data");
  label.dataset.chatId = id;
  check.type = "checkbox";
  check.dataset.chatId = id;
  copy.append(element("span", "chat-title"), element("span", "chat-project"));
  label.append(check, copy, element("span", "badge"));
  return label;
}

function renderActivity(items, on) {
  const key = JSON.stringify(items);
  if (key !== activityKey) {
    activityKey = key;
    controls.activity.replaceChildren(...items.map(item => {
      const row = element("div", "activity-row");
      const copy = element("div", "chat-data");
      copy.append(element("span", "activity-title", item.title), element("span", "activity-detail", item.detail));
      row.append(copy);
      return row;
    }));
  }
  controls.emptyActivity.hidden = items.length > 0;
  controls.emptyActivity.textContent = on ? "等待所选对话完成" : "暂无完成记录";
}

function element(tag, className, text) {
  const node = document.createElement(tag);
  node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

controls.monitorToggle.addEventListener("click", () => update(snapshot?.monitoring ? "stop" : "start"));
controls.refresh.addEventListener("click", async () => {
  if (invoke) await update("refresh");
  else await begin();
});
controls.search.addEventListener("input", render);
controls.onlySelected.addEventListener("change", render);
controls.onlyRunning.addEventListener("change", render);
controls.showSideChats.addEventListener("change", render);
controls.chatList.addEventListener("change", event => {
  const input = event.target;
  if (input instanceof HTMLInputElement && input.dataset.chatId) {
    update("select", { id: input.dataset.chatId, selected: input.checked });
  }
});
controls.chooseMusic.addEventListener("click", () => update("music"));
controls.preview.addEventListener("click", () => update("preview"));
controls.stopMusic.addEventListener("click", () => update("silence"));
controls.volume.addEventListener("input", () => { controls.volumeValue.textContent = controls.volume.value + "%"; });
controls.volume.addEventListener("change", () => update("volume", { value: Number(controls.volume.value) }));
controls.loop.addEventListener("change", () => update("loop", { enabled: controls.loop.checked }));
document.addEventListener("visibilitychange", () => { if (!document.hidden) update("state"); });
window.addEventListener("pagehide", close, { once: true });

function close() {
  closed = true;
  clearInterval(timer);
}

async function begin() {
  controls.refresh.disabled = true;
  try {
    await connect();
    await update("state");
    clearInterval(timer);
    timer = setInterval(() => { if (!document.hidden) update("state"); }, 2200);
  } catch (error) {
    sourceError = error.message;
    render();
  }
}

begin();
