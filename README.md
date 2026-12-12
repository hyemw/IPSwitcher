# IPSwitcher 网关切换

一键切换 Windows 网关的小工具。适合家里/办公室有两条出口线路（例如主路由 + 旁路由）、需要经常来回切网关的人。

## 功能

- 两条可命名线路（默认「主线路 / 副线路」）+ DHCP 自动获取，一键切换
- 全局热键 Ctrl+Alt+1 / 2 / 3，托盘右键一键切换，当前线路一眼可见
- 切换后回读配置并等待网关连通验证，失败自动回滚，可撤销上次切换
- DNS 主备分离：主 DNS 跟随网关，备 DNS 默认阿里云 223.5.5.5
- IP 不变时只换默认路由，断网窗口更短
- 可选开机自启（进托盘）、可选切换时禁用 IPv6
- 配置保存在 `%AppData%\IPSwitcher\config.json`，切换日志同目录

## 使用

从 Releases 下载，运行后按 UAC 提示允许（修改网络配置需要管理员权限）。
首次使用先选网卡、填好两条线路的 IP/掩码/网关，保存后即可用热键或托盘切换。

> 未签名版本下载运行时 Windows 可能弹 SmartScreen 提示，点「更多信息 → 仍要运行」。
> 签名版发布后此提示会逐步消失，见下方 Code signing policy。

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
