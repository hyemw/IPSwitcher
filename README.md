![IPSwitcher](docs/banner.png)

# IPSwitcher 网关切换 + 离线模式 + YAML 节点工具

[![Build](https://github.com/hyemw/IPSwitcher/actions/workflows/build.yml/badge.svg)](https://github.com/hyemw/IPSwitcher/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/hyemw/IPSwitcher)](https://github.com/hyemw/IPSwitcher/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/hyemw/IPSwitcher/total)](https://github.com/hyemw/IPSwitcher/releases)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

一键切换 Windows 网关的小工具。适合家里/办公室有两条出口线路（例如主路由 + 旁路由、双宽带、双出口），需要经常来回切网关的人。另外内置离线的「YAML 节点添加与检查」工具，给手机 Surfing / 软路由 OpenClash 两份 Clash/Mihomo 配置添加节点、按地区归类并做语法与逻辑检查，订阅链接不上传、不保存。

手动改网关要打开设置、点四五层菜单、改完还不确定生效没有。IPSwitcher 把它变成一个热键：**Ctrl+Alt+1 主线路，Ctrl+Alt+2 副线路，Ctrl+Alt+3 DHCP，Ctrl+Alt+4 离线（断外网保留局域网），Ctrl+Alt+5 彻底断网（禁用网卡）**，托盘右键也能切。

## 功能

- 两条可命名线路（默认「主线路 / 副线路」，名字随便改）+ DHCP 自动获取，一键切换
- 全局热键 Ctrl+Alt+1 / 2 / 3 / 4 / 5，托盘右键一键切换，当前状态一眼可见
- 两种离线模式：**离线（Ctrl+Alt+4）**去掉默认网关断开外网，保留局域网（NAS、打印机照常）；**彻底断网（Ctrl+Alt+5）**直接禁用网卡。两种都能用 Ctrl+Alt+1/2/3 或「撤销上次」一键恢复
- 切换后回读配置并等待网关连通验证（断线重连有延迟，会耐心重试），失败自动回滚，可撤销上次切换
- DNS 主备分离：主 DNS 跟随网关，备 DNS 默认阿里云 223.5.5.5
- IP 不变时只换默认路由，断网窗口更短
- Google Material 风格界面，免安装，单文件 exe
- 可选开机自启（进托盘）、可选切换时禁用 IPv6
- 配置保存在 `%AppData%\IPSwitcher\config.json`，切换日志同目录
- 内置「YAML 节点添加与检查」离线工具（主界面按钮或托盘菜单打开）：给手机 Surfing / 软路由 OpenClash 两份 Clash/Mihomo 配置添加订阅、单个节点链接与内网节点，支持地区归类、删除/屏蔽过期节点、内网与群晖直连规则，生成后做 YAML 语法与逻辑检查；纯本地运行，订阅链接不上传、不保存；v2.3.1 起界面简化为手机/软路由双菜单（两边独立），修复导出未应用提醒与下载丢失，其它地区组对自归类节点做精确全名豁免不再被排除过滤误杀；v2.4.1 修复内置 Surfing 模板为完整原版（含管理面板与 TPROXY 接管字段），填槽保留原前缀、香港组自动排除中转、内网/直连默认不勾、面板缺失硬检查；v2.3.2 新增自定义分流（域名指定目标策略组，如把某网站指定走 AI 组）、规则命中模拟（输入域名看命中哪条规则走哪个组）、配置对比（两份 YAML 增删变化，订阅链接打码）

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
