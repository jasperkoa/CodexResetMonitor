# CodexResetMonitor

一个 Windows 托盘工具，每 5 分钟检查 Tibo 的 Codex 重置预告和当前 ChatGPT 账号的实际额度，分别弹窗提醒。它可以独立运行，额度查询复用了 [ScreenCover](https://github.com/jasperkoa/ScreenCover) 的本机 Codex 读取逻辑。

## 下载和启动

1. 下载 [Windows 压缩包](https://github.com/jasperkoa/CodexResetMonitor/releases/latest/download/CodexResetMonitor-windows.zip)，解压到一个固定目录。从 v0.1.0 升级时，先从托盘退出监测，再替换原目录中的 EXE，然后重新启动。
2. 在 Windows 10 或 11 上安装 .NET Framework 4.8，以及带有 `codex.exe` 的 Codex 桌面版或 CLI。使用自己的 ChatGPT 账号登录 Codex。
3. 双击 `CodexResetMonitor.exe`。打开任务栏通知区域，双击「Codex 额度监测」图标即可查看当前额度、下次预计刷新时间和公告来源。
4. 右键托盘图标可选择「立即检查」或勾选「登录 Windows 时启动」。首次启动会记录当前额度作为比较基线。

## 提醒规则

| 功能 | 触发条件和显示内容 |
| --- | --- |
| Tibo 重置预告 | 检查 Codex Resets 收录的待执行公告，核对原帖后显示置顶提醒。弹窗并列显示新加坡时间（SGT）和美国太平洋时间（PST 或 PDT）。原帖只给日期或截止期限时，按相应精度显示。点击「我知道了」后关闭该条预告。 |
| 账号额度提前恢复 | 同一用户、工作区、套餐和额度窗口的剩余比例上升，且距离原定刷新还有两分钟以上时，显示恢复前后的百分比。相邻成功采样须在 15 分钟内。查看公告和看到账号额度恢复是两个独立事件。 |
| 满额后启动倒计时（默认关闭） | 勾选「额度回满时发一条 Codex 消息」。主额度窗口从低于 100% 回满，且其他主窗口仍有可用额度时，程序会复查登录身份和额度，打开可见的 Codex CLI，发送一条只需回复 `OK` 的消息，执行后关闭窗口。同一轮多个窗口回满只发一条。 |

日常轮询只读取额度和公开公告。开启满额消息后，实际发送的消息会使用少量 Codex 额度。持续满额或重启不会重发，结果显示在「监测状态与记录」。全局重置后的新周窗口从下一次实际使用 Codex 开始，下次刷新时间以账号返回值为准。[OpenAI 支持团队说明](https://community.openai.com/t/my-end-of-week-date-got-moved/1396556/3)

预告显示在屏幕右上角，查看原帖后仍会保留。未确认就退出监测器或注销 Windows，下次运行会继续显示。确认过的同一条预告不会在下一次检查时重复弹出。多条预告依次确认，期间账号额度实际恢复仍会在右下角单独提醒。

预告来自第三方索引。首次运行或升级时，监测器也会检查索引中仍待执行的预告；两次轮询之间已经发布并撤下的帖子可能错过。[公告索引](https://codex-resets.com/) · [Tibo 原帖账号](https://x.com/thsottiaux)

## 可选的 SSH 公告中转

默认由 Windows 直接读取公告。如果已有可通过 OpenSSH 无交互登录的主机，并已在本机核对和信任它的主机密钥，可让该主机代为读取公开公告。远端需要安装 `curl`。

在 PowerShell 中输入自己配置的 SSH 主机别名。该值保存在当前 Windows 用户的本地环境变量中。

```powershell
$relay = Read-Host '输入你的 OpenSSH 主机别名'
[Environment]::SetEnvironmentVariable('CODEX_RESET_SSH_HOST', $relay, 'User')
```

退出后重新打开监测器，在托盘勾选「公告优先经 SSH 获取（Windows 备用）」。SSH 失败或公告数据过期时，程序会改由 Windows 读取。账号额度查询和满额消息均在本机执行。

## 本机数据与退出

采样基线、设置、公告记录和最近一次满额消息的结果保存在 `%LOCALAPPDATA%\CodexResetMonitor\state.json`。登录凭据由本机 Codex 管理。登录自启动记录当前 EXE 的路径；移动程序后，可在新位置重新勾选自启动。

右键选择「退出监测」，也可以在程序目录运行 `.\CodexResetMonitor.exe --stop`。要卸载，先取消「登录 Windows 时启动」并退出，再删除解压目录；如需清除历史记录，一并删除上述本机数据目录。

## 从源码构建

在仓库根目录运行以下 PowerShell 命令。构建使用 Windows 自带的 .NET Framework C# 编译器，无需安装 NuGet 包。

```powershell
.\tests\run.ps1
.\build.ps1 -Package
```

构建结果为 `dist\CodexResetMonitor.exe` 和 `dist\CodexResetMonitor-windows.zip`。仅需 EXE 时运行 `.\build.ps1`。程序以当前 Windows 用户权限运行。

本项目采用 [MIT 许可证](LICENSE)。
