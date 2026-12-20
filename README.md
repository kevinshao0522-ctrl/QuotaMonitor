# Windows AI 额度监视器（QuotaMonitor）

Windows 桌面额度小组件，支持 Codex、Google Antigravity 和 Claude Code。使用 C#、WPF 和 .NET 8 开发。

## 首次运行前

各平台默认启用，可在设置中关闭。Codex 和 Antigravity 使用本机已登录的命令行工具。Claude Code 集成会在内存中读取本机 ~/.claude/.credentials.json 中的 OAuth 访问令牌，使用它向 https://api.anthropic.com/api/oauth/usage 查询用量。该接口可能随服务端变更。请勿将凭据、账号信息或未脱敏的输出提交到仓库。

在 Windows 上安装 .NET 8 SDK 后，从仓库根目录运行以下命令。

~~~powershell
dotnet run --project .\src\QuotaMonitor.Desktop\QuotaMonitor.Desktop.csproj
~~~

## 功能特性

- **Codex（ChatGPT Plus）**：通过官方 `codex app-server --stdio` 读取 5 小时（300 分钟）与每周（10080 分钟）真实剩余额度，按 `windowDurationMins` 匹配窗口。
- **Google Antigravity（Google AI Pro）**：通过官方 `agy login --status` 与 `agy usage --json` 动态列出全部模型组，共享额度的同组模型只显示一份，不硬编码组名或组数。
- **单账号隔离**：仅跟随官方客户端当前登录的一个账号；切号时清理旧数据并丢弃旧请求迟到响应；退出登录时清空界面；仅在本地保存不可逆 SHA-256 匿名标识，不存储密码、Cookie 或令牌。
- **桌面常驻小组件**：
  - 默认贴在桌面层（普通应用窗口可覆盖，按 `Win+D` 显示桌面时仍可见）。
  - 点击右上角 **`[置顶]`** 可随时切换窗口置顶与恢复桌面层。
  - 支持左键拖动、在 **`[设置]`** 中调整透明度（35%–100%），自动记忆位置与透明度，并防止窗口停留在已断开的显示器上。
- **定时刷新与异常保护**：
  - 启动即查，之后各平台独立每 60 秒自动刷新（无请求叠加），休眠唤醒自动补查。
  - 本地时钟计算重置倒计时，鼠标悬停显示具体本地日期和时间；到达重置时刻后显示“待确认”。
  - 断网或读取异常时保留同一账号上次成功的数据并标注“已过期”与上次更新时间，自动重试恢复；未知值永不伪装为 `0%`。
- **分级变色与去重系统通知**：
  - 剩余额度变色：`> 50%` 绿色、`20%–50%` 黄色、`10%–20%` 橙色、`≤ 10%` 红色，同时保留文字与百分比。
  - 降至 **20% / 10% / 5%** 时发送 Windows 原生通知，按平台、匿名账号、额度组、窗口、周期与阈值跨重启去重；单次跨过多档时仅发送最紧急一档并登记已跨过档位。

## 依赖环境

### 运行发布包（用户侧）
发布包已自包含 .NET 8 运行时（无需安装 .NET SDK/Runtime），但仍需本机具备并登录两款官方客户端/CLI：
1. **Codex**：已安装 Codex 客户端或 CLI（实测版本 `codex-cli 0.179.0-alpha.5.1`），并已登录 ChatGPT Plus 账号。
   - 程序会自动从 `PATH` 以及 `%USERPROFILE%\.codex\.sandbox-bin\codex.exe`、`%USERPROFILE%\.codex\plugins\.plugin-appserver\codex.exe` 探测。
2. **Google Antigravity CLI（`agy` ≥ v1.5.22）**：实测版本 `1.6.1`，复用 Google AI Pro 账号登录态。
   - 请从 [Google 官方安装说明](https://antigravity.google/docs/install/) 获取 CLI。
   - 程序会自动从 `PATH` 以及 `%LOCALAPPDATA%\agy\bin\agy.exe` 探测。
   - 如尚未登录，可执行 `agy login` 或在 Antigravity 桌面端登录。

### 源码构建与测试（开发侧）
- Windows 10 / 11（x64）
- .NET 8 SDK（实测版本 `8.0.428`）

## 构建、测试与发布命令

> 若 `dotnet` 安装在用户目录 `%USERPROFILE%\.dotnet`，请先将其加入当前终端 `PATH` 或使用完整路径 `%USERPROFILE%\.dotnet\dotnet.exe`。

```powershell
# 1. 构建 Release
dotnet build .\QuotaMonitor.sln -c Release

# 2. 运行全部自动化测试
dotnet test .\QuotaMonitor.sln -c Release --verbosity normal

# 3. 发布 Windows x64 自包含程序
dotnet publish .\src\QuotaMonitor.Desktop\QuotaMonitor.Desktop.csproj `
  -c Release -r win-x64 --self-contained true -o .\publish\win-x64
```

## 运行与退出

- **启动**：直接双击或运行 `.\publish\win-x64\QuotaMonitor.exe`。
- **托盘操作**：右键点击系统托盘中的 **`Q`** 图标，可选择“显示小组件 / 切换置顶 / 立即刷新 / 退出”。
- **退出**：点击小组件 **`[设置]` → `[退出]`**，或在系统托盘右键菜单点击 **`退出`**。
- **本地配置与去重文件**：保存在 `%LOCALAPPDATA%\QuotaMonitor\`（`settings.json` 与 `notification-state.json`），不含任何账号凭据。

## 故障排查

1. **提示“未找到 codex CLI / 未找到 agy CLI”**：确认对应 CLI 已安装于默认目录或已加入 `PATH`；另一侧可用平台不受影响，会继续正常刷新。
2. **提示“未登录”**：在对应官方客户端或 CLI 重新登录后，等待最多 60 秒（或点击“立即刷新”）即可自动恢复。
3. **收不到 Windows 通知**：请检查 Windows“设置 → 系统 → 通知”是否开启、专注助手/勿扰模式是否关闭；也可在小组件 **`[设置]` → `[测试通知]`** 验证通知通道。系统关闭通知时程序不会崩溃，界面变色与倒计时仍正常工作。
4. **窗口找不到（如拔掉外接显示器后）**：右键托盘图标点击 **`显示小组件`**，或重启程序，小组件会自动回归当前主屏可视区域。

## License

[MIT](LICENSE)
