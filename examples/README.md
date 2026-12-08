# 演示发布目录

`release_client/` 只是给 PackMan 做扫描和 exclude 演示用：

- 应进入 manifest：`mods/example-mod.jar`、`config/example.toml`
- 默认应被排除：`debug.tmp`、`mods/example-mod.jar.lang.bak`、`saves/**`

使用方法：

1. 打开 `PackMan.exe`。
2. 发布目录选择本目录下的 `release_client`。
3. 版本号填 `1.0.0`，输出保持 `release_client/manifest.json`。
4. 点击“生成 manifest”，再点击“重新扫描并复查”。
5. 复查结果中应能在“已排除”一栏看到上面三个演示文件。

注意：这不是一个可启动的 Minecraft 整合包，也不要把真实的 `.minecraft`
直接选成发布目录。
