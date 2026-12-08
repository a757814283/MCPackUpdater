# MCPackUpdater Unraid 应用模板

模板文件：`mcpackupdater.xml`

对应镜像：

```text
a757814283/mcpackupdater:latest
```

> 镜像 `a757814283/mcpackupdater:latest` 发布在 Docker Hub。模板首次安装或升级时都会拉取该镜像；更新服务器版本后，在 Unraid 的 Docker 页面对容器执行 “Force Update” 即可。

## 安装方式

把 `mcpackupdater.xml` 放到 Unraid 闪存盘：

```text
/boot/config/plugins/dockerMan/templates-user/mcpackupdater.xml
```

然后在 Unraid 的 **Docker → Add Container** 中选择 MCPackUpdater 模板，或通过 Community Applications 添加这个模板。

## 创建容器时必须配置

| 配置 | 默认值 | 说明 |
| --- | --- | --- |
| WebUI Port | `8080` | 管理页面和 manifest 的 HTTP 端口 |
| Overrides Directory | `/mnt/user/appdata/mcpack/overrides` | 发布根目录，必须持久化 |
| Manager State Directory | `/mnt/user/appdata/mcpack/manager-state` | 状态和变更记录，不能放在 overrides 内 |
| Admin Username | `admin` | HTTP Basic 用户名 |
| Admin Password | 空 | **必填**；为空时容器会启动失败 |
| Max Upload Bytes | `8589934592` | ZIP 上传上限，默认 8 GiB |

访问：

```text
后台：http://<unraid-ip>:8080/admin/
最新 manifest：http://<unraid-ip>:8080/overrides/latest/manifest.json
```

浏览器打开后台时会要求输入 Basic 用户名和密码。

## 数据布局

```text
/mnt/user/appdata/mcpack/
├─ overrides/
│  ├─ latest/             当前版本（含 manifest.json）
│  └─ 1.0.3/              旧版本归档
└─ manager-state/         state.json、excludes.txt、版本变更记录、上传临时文件
```

> 模板默认路径继续沿用 `mcpack` 目录名，方便从旧版模板无损升级；新安装也可以改成 `mcpackupdater`，只要 Overrides 与 Manager State 保持分离即可。

首次启动会把 overrides 中已有的扁平内容移动到 `latest/`，并从现有 `manifest.json` 读取当前版本号。不要把整个 `.minecraft` 或玩家数据目录设为 overrides。

## 发布新版本

1. 打开后台，输入新版本号。
2. 上传完整 ZIP。ZIP 根目录就是 latest 目录内容。
3. 后台会按当前排除规则生成新 manifest，统计分析新增/更新/删除，归档旧 latest，并把新内容放入 latest。
4. 每个版本都能在页面上查看变更详情。
5. 归档版本可以点击“删除”移除；当前 latest 不能删除。

## 排除规则与手动刷新 manifest

管理页的“发布排除规则”面板可以维护不应由 PackUp 管理的文件（玩家本地配置、启动器状态等）：

- 每行一个 fnmatch 模式，相对 `latest` 的 POSIX 路径；`*` 可以跨目录，`#` 开头为注释。
- 规则保存在 `manager-state/excludes.txt`，容器重启后保留；首次启动会写入一组常见的客户端配置默认值。
- 发布新版本时自动应用。修改规则后点击“重新生成 latest manifest”，会按当前规则重新扫描 `latest` 并重写 manifest；版本号保持不变，不会归档或生成新版本。
- 被排除的文件仍在 `latest` 目录里，但不出现在 manifest 中，PackUp 不会下载或覆盖它们。从 manifest 移除的旧文件，客户端下次启动时会按条件删除处理：玩家改过的保留，未改过的删除前备份。

也可以在现有版本的 `latest` 内容被手工调整后，用同一个按钮刷新 manifest，无需重新上传完整 ZIP。

如果某个文件（尤其是 `.data.json` 这类点文件）下载 404，请检查 Unraid 前面的 Nginx/SWAG 是否全局拦截了隐藏文件，并确认 PackUp manifest 地址是 `/overrides/latest/manifest.json`。

## 安全提醒

- 管理页使用 HTTP Basic，建议放在 Unraid 的 HTTPS 反向代理后面。
- `manager-state` 不要通过 Web 服务器对外暴露。
- 只把确认可公开的客户端文件放进 overrides。
- 如果反向代理限制上传大小，需同步调整 nginx 的 `client_max_body_size` 或代理限制。
- 这个单容器镜像由应用直接提供 `/overrides` 和 `/admin`；生产环境若使用仓库中的 nginx Compose 配置，可以由 nginx 提供静态文件，管理 API 仍由后台处理。
