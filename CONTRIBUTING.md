# 贡献指南

感谢参与 MCPackUpdater。提交改动前请先阅读以下约定。

## 环境

- Windows 10/11
- .NET 9 SDK
- 修改 Docker 相关文件时，建议安装 Docker Desktop

## 构建与测试

```powershell
dotnet build .\MCPackUpdater.sln
dotnet test .\tests\McPack.Core.Tests\McPack.Core.Tests.csproj
```

发布客户端/服务端 exe：

```powershell
powershell -ExecutionPolicy Bypass -File .\build\publish.ps1
```

## 代码约定

- 共享逻辑放在 `src\McPack.Core`，客户端和服务端都通过它处理 manifest、哈希和路径校验。
- manifest 的 JSON 字段顺序和字节稳定性属于兼容性契约，修改时必须补测试。
- 路径安全校验属于安全边界，不允许放宽到目标目录以外的写入。
- 修改更新/删除行为时，必须覆盖“玩家改过的文件保留、未改过的文件备份后删除”的条件删除测试。

## 发布相关

- Docker 镜像：`a757814283/mcpackupdater`
- 推送 `v*` tag 会触发 GitHub Release 和 Docker Hub 工作流。
- 不要在发布目录中放入玩家存档、日志、启动器文件或旧的 `manifest.json`。
