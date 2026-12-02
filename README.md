# Codex 完工提醒

在 Windows 上监控一个或多个本机 Codex 对话，并在工作完成时播放你选择的音乐。可以独立打开桌面面板，也可以从 Codex 对话侧栏使用。

- 搜索对话，按进行中或已选筛选。打开「显示侧边对话」可查看并单独勾选侧边对话。
- 可同时监控多个对话，监控期间也能调整勾选。已选项被筛选隐藏时，内嵌面板会标出隐藏数量。
- 普通对话在回合正常完成时提醒，使用 Goal 的对话在目标完成时提醒。提醒后自动取消该对话的勾选。
- 支持本地选曲、试听、音量调节、循环播放和最近完成记录。最后一条完成后，循环播放会继续，直到点击「停止播放」。
- 内嵌版关闭侧栏后，Windows 本地进程继续监控和播放。

## 构建与安装

需要 Windows x64、.NET 9 SDK（含 Windows Desktop Runtime）、Node.js 和支持本地插件的 Codex 桌面版。

在仓库根目录打开 PowerShell，运行：

```powershell
./codex-completion-plugin/Build-Plugin.ps1 -OutputDirectory "$PWD/.output/marketplace"
codex plugin marketplace add "$PWD/.output/marketplace"
codex plugin add codex-completion-panel@completion-panel-local
```

重新打开 Codex，在新的本机对话中输入 `@完工提醒 打开完工提醒面板`。选好对话和音乐后，点击「开始监控」。

## 插件只显示文字时

如果 Codex 收到了插件的文字回执，但侧栏没有显示面板，请从仓库根目录运行已构建包里的本机入口。

```powershell
node ./.output/marketplace/plugins/codex-completion-panel/local-panel.mjs
```

在 Codex 内置浏览器打开命令输出的地址。入口仅监听本机，使用时请保留 PowerShell 窗口。按 Ctrl+C 关闭入口，已启动的监控仍由 Windows 后台处理。

## 独立桌面程序

同一安装包内也包含独立桌面程序，可直接启动：

```powershell
./.output/marketplace/plugins/codex-completion-panel/bin/CodexCompletionPanel.exe
```

## 项目结构

- `codex-completion-panel/` 包含 WPF 桌面程序、本机状态读取和音频播放。
- `codex-completion-plugin/` 包含 MCP 服务、侧栏界面和插件打包脚本。

组件之间通过 Windows 命名管道通信。音乐从本机文件播放。对话状态依赖当前 Codex 的本地日志和数据库格式，Codex 更新后可能需要适配。
