<p align="center">
  <img src="docs/assets/banner.svg" alt="IPSwitcher — Windows 网关一键切换" width="880">
</p>

<p align="center">
  <strong>一键切换 Windows 网关的小工具。手动改网关要翻四五层菜单，IPSwitcher 把它变成一个热键。</strong>
</p>

<p align="center">
  <a href="https://github.com/hyemw/IPSwitcher/actions/workflows/build.yml"><img src="https://github.com/hyemw/IPSwitcher/actions/workflows/build.yml/badge.svg" alt="Build"></a>
  <a href="https://github.com/hyemw/IPSwitcher/releases/latest"><img src="https://img.shields.io/github/v/release/hyemw/IPSwitcher" alt="Release"></a>
  <a href="https://github.com/hyemw/IPSwitcher/releases"><img src="https://img.shields.io/github/downloads/hyemw/IPSwitcher/total" alt="Downloads"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT"></a>
</p>

适合家里/办公室有两条出口线路（主路由 + 旁路由、双宽带、双出口），需要经常来回切网关的人。另内置离线的「YAML 节点添加与检查」工具，给手机 Surfing / 软路由 OpenClash 配置添加节点并做检查，订阅链接不上传、不保存。

## 热键一览

| 热键 | 模式 | 说明 |
|---|---|---|
| `Ctrl+Alt+1` | 主线路 | 切到主网关 |
| `Ctrl+Alt+2` | 副线路 | 切到副网关 |
| `Ctrl+Alt+3` | DHCP | 自动获取 |
| `Ctrl+Alt+4` | 离线 | 去掉默认网关断外网，保留局域网（NAS、打印机照常） |
| `Ctrl+Alt+5` | 彻底断网 | 直接禁用网卡 |

托盘右键也能切，当前状态一眼可见。两种离线模式都能用 `Ctrl+Alt+1/2/3` 或「撤销上次」一键恢复。

## 功能

| | |
|---|---|
| **两条可命名线路** | 默认「主线路 / 副线路」，名字随便改，IP/掩码/网关/DNS 一屏填全 |
| **切换可验证** | 切换后回读配置并等待网关连通验证（断线重连有延迟，会耐心重试），失败自动回滚，可撤销上次切换 |
| **DNS 主备分离** | 主 DNS 跟随网关，备 DNS 默认阿里云 223.5.5.5 |
| **断网窗口短** | IP 不变时只换默认路由 |
| **免安装** | 单文件 exe，可选开机自启（进托盘）、可选切换时禁用 IPv6 |
| **配置本地保存** | `%AppData%\IPSwitcher\config.json`，切换日志同目录 |

## 内置 YAML 节点工具

主界面按钮或托盘菜单打开，纯本地运行，订阅链接不上传、不保存。

- 给手机 Surfing / 软路由 OpenClash 两份 Clash/Mihomo 配置添加订阅、单个节点链接与内网节点
- 按地区归类，删除/屏蔽过期节点，内网与群晖直连规则
- 自定义分流（域名指定目标策略组）、规则命中模拟（输入域名看命中哪条规则走哪个组）、配置对比（两份 YAML 增删变化，订阅链接打码）
- 生成后做 YAML 语法与逻辑检查，手机/软路由双菜单独立

## 适合谁

- 家里有主路由 + 旁路由，想按需切换出口的
- 双宽带 / 双出口，需要手动选线路的
- 公司和家里网关不同，笔记本 IP 配置要来回改的
- 同时维护手机 Surfing 和软路由 OpenClash 配置，经常手工改 YAML 加节点、怕改出引用错误的
- 有时需要一键断网（专注、测试离线行为、临时隔离），又不想拔网线或翻设置禁用网卡的

## 使用

1. 从 [Releases](https://github.com/hyemw/IPSwitcher/releases/latest) 下载 `IPSwitcher.zip`，解压
2. 运行 `IPSwitcher.exe`，按 UAC 提示允许（修改网络配置需要管理员权限）
3. 首次使用先选网卡、填好两条线路的 IP/掩码/网关，保存后即可用热键或托盘切换

> 未签名版本下载运行时 Windows 可能弹 SmartScreen 提示，点「更多信息 → 仍要运行」。
> 签名版发布后此提示会逐步消失，见下方 Code signing policy。

## 常见问题

**为什么需要管理员权限？**
修改网卡 IP/网关/DNS 是系统级操作，Windows 要求管理员权限。本程序开源，代码就在 `src/IPSwitcher.cs`，可以自己审查或编译。

**切换后提示验证失败，但其实能上网？**
有些网关不回 ping。可以先看日志确认配置已生效；如果网关确实不回 ping，在 Issue 里告诉我你的设备型号，我来调整检测方式。

**会改我其他网卡的配置吗？**
不会，只改你选中的那张网卡。

**离线和彻底断网有什么区别？怎么恢复？**
离线（Ctrl+Alt+4）只是去掉默认网关：外网断开，局域网里的 NAS、打印机、软路由管理页还能访问。彻底断网（Ctrl+Alt+5）是禁用整张网卡，什么都连不上。恢复都一样：按 Ctrl+Alt+1/2/3 切回任意线路，或点「撤销上次」。命令行也支持 `--mode 4` / `--mode 5`，可做桌面快捷方式。

## 本地编译

需要 .NET Framework 4.8（Windows 10/11 自带）。在 `src` 目录运行 `build.bat`，
或用 Visual Studio / `dotnet build src/IPSwitcher.csproj -c Release`。

## 隐私

This program will not transfer any information to other networked systems unless
specifically requested by the user or the person installing or operating it.
本程序不收集、不上传任何数据；仅在本机修改所选网卡的 IP/网关/DNS 配置，
连通性检测只 ping 你自己填写的网关地址。详见 [PRIVACY.md](PRIVACY.md)。

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [hyemw](https://github.com/hyemw)
- Approvers: [hyemw](https://github.com/hyemw)

## License

[MIT](LICENSE)

---

如果这个小工具帮到了你，点个 Star ⭐ 是对我最大的鼓励，也能帮项目更快拿到免费代码签名，让以后的下载不再弹安全警告。
