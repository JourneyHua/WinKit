# 更新事务隔离探针

UpdateInstallerProbe.csproj 直接链接更新器源码，没有主产品 ProjectReference。可单独构建，不会构建或发布 WinKit：

```powershell
dotnet build tools/UpdateInstallerProbe/UpdateInstallerProbe.csproj -c Release --nologo
dotnet tools/UpdateInstallerProbe/bin/Release/net10.0/WinKit.UpdateInstallerProbe.dll --fixture <框架依赖单文件WinKit.exe>
```

仅支持 Windows x64，并要求有可用的 x64 .NET 10 Desktop Runtime。输入正式未压缩 FDD bundle，夹具只读且不执行；所有替换均为唯一临时根中的合成“原文件”和复制包，不替换真实应用、不联网、不改注册表/ACL/持久 TEMP 或安装运行时。

覆盖成功 FDD 替换、版本/大小/hash/PE/bundle 重验、固定句柄/原文件身份/父目录/硬链接/重解析防护、取消、占用、恢复保护与清理。运行时检测单独检查 x64 环境根、通用环境根、注册安装根、默认根的优先级；已选中但不兼容的根不能与其它安装拼接。

事务级 Action seam 仅由源码链接探针传入：模拟准备时缺失运行时、准备成功后运行时消失。生产默认固定调用只读兼容性检查，并在最后一次身份/hash 验证后、第一次替换重命名前再查一次。两项拒绝均断言原路径和原 hash 保留、已验证下载包保留、事务临时保护清理。协议还验证 runtime-missing 类型和手动安装反馈。

此探针不证明实际下载器、进程退出/重启、提升和 UI 的全链路验收；真实 E2E 入口及副作用见相邻 UpdateEndToEndProbe 说明。若默认临时目录失败，保留原失败；如另设进程级隔离目录，单独报告，不修改主机/用户持久 TEMP、权限或安全设置。
