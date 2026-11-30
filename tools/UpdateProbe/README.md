# 更新纯夹具

`UpdateProbe.csproj` 直接链接更新器服务与偏好源码。它使用模拟 HTTP，不访问发布站点、不启动下载的 EXE，也不安装更新。

## 只检查偏好、时钟和文件锁

```powershell
dotnet build tools/UpdateProbe/UpdateProbe.csproj -c Release --nologo
dotnet tools/UpdateProbe/bin/Release/net10.0/WinKit.UpdateProbe.dll --preferences-only
```

该模式不需要发布物，仅在本次唯一临时目录写 JSON、锁文件和原子写入夹具，并在结束时清理这些文件。覆盖未来时间的五分钟容差边界、UTC 持久化、重开实例后的 24 小时间隔、禁用状态、临时锁竞争、最长约一秒的锁重试、多个实例只预留一次、锁持有者更新状态后的合并读取，以及保存失败不消耗检查间隔。

偏好规则：上次自动检查时间比当前 UTC 时间超前**至多五分钟**时继续节流；超前**超过五分钟**视为时钟纠正后的异常旧时间，允许一次自动检查。只读到期检查不会重写文件，真正预留会在独占文件锁内将时间保存为当前 UTC，成功保存后才返回成功。失败或取消的联网尝试仍按既有规则节流 24 小时。

文件锁仅对 Windows 共享冲突与锁冲突错误（32、33）作 10 至 50 毫秒退避，使用单调时钟控制约一秒预算；持续占用会抛出原始错误。每次获得锁后重新读取最新状态，设置启用开关不会覆盖其它实例写入的检查时间。非法目录、重解析路径、访问拒绝等错误不会按锁竞争重试。

## 完整下载合同回归

```powershell
dotnet tools/UpdateProbe/bin/Release/net10.0/WinKit.UpdateProbe.dll --fixture <已发布的自包含WinKit.exe>
```

可追加 `--framework-dependent-fixture <框架依赖WinKit.exe>` 验证这类产物不能作为下载或缓存中的自动更新候选。EXE 夹具只读；所有模拟下载和偏好均使用唯一临时目录。仅有归档、压缩变体、框架依赖变体或其它架构 EXE 时，不会替代正式的 x64 自包含更新资产。

使用系统 `dotnet` 宿主可以避免工作区生成的 apphost 自身完整性标签影响纯夹具。若测试进程需要专用临时目录，仅设置该次进程的 `TEMP`/`TMP` 并记录实际命令；这类隔离通过不代表默认用户临时目录或默认 apphost 环境通过。不要修改用户持久环境、ACL 或安全策略。
