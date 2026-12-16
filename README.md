# MCPackUpdater：Minecraft 整合包发布与自动更新工具

[![CI](https://github.com/a757814283/MCPackUpdater/actions/workflows/ci.yml/badge.svg)](https://github.com/a757814283/MCPackUpdater/actions/workflows/ci.yml)
[![Docker Hub](https://img.shields.io/badge/docker-a757814283%2Fmcpackupdater-2496ED?logo=docker&logoColor=white)](https://hub.docker.com/r/a757814283/mcpackupdater)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

## 客户端更新：
通过配合各种启动器的 “游戏启动前命令” 功能实现，在启动游戏之前会先运行本工程的客户端更新工具，工具在检查以及更新之后会自动退出，启动器会继续启动游戏。
<img width="1920" alt="SHANA 4 20 3 7625 2026 12 09 - 05 47 03 10 (2)" src="https://github.com/user-attachments/assets/470ba308-f0a1-4c4e-a9bf-8ad2d716c6e6" />

## Docker后台：
可以实现版本更新，管理，删除，在线编辑以及在线发布版本功能。
只需要部署在一台公网可以访问的服务器即可，推荐使用HTTPS反代理以提高安全性。

### 服务器搭建方法
```
  docker run -d --name mcpackupdater --restart unless-stopped \                                                                                                                              
    -p 8080:8080 \                                                                                                                                                                           
    -e MCPACK_ADMIN_USERNAME=admin \                                                                                                                                                         
    -e MCPACK_ADMIN_PASSWORD='change-me' \                                                                                                                                                   
    -v /opt/mcpackupdater/data:/data \                                                                                                                           
    a757814283/mcpackupdater:latest                               
```

<img width="1508" height="1615" alt="McPack-版本发布-12-09-2026_05_55_AM" src="https://github.com/user-attachments/assets/868fa14c-f596-403d-ba73-a84abc041971" />


## 以下由AI生成的README：
这是一套纯 Windows / C# / .NET 9 工具，用来维护由你自己控制的 Minecraft 客户端整合包：

- **PackMan**：服务端 WPF 发布工具。扫描专门的发布目录，应用 exclude，计算 SHA-1，生成稳定的 `manifest.json`，并在发布前复查差异；也可以对比新旧两个发布目录，生成只包含变更文件的差异包 ZIP。
- **PackUp**：客户端 WPF 自动更新器。双击运行；首次启动通过界面设置 manifest 地址和目标游戏目录，之后自动更新；修复受管文件、条件删除过期文件，成功后直接退出。
- **McPack.Core**：两端共享的 manifest、哈希、路径安全、扫描和更新引擎。

> **最重要的一条：PackMan 的发布目录必须是专门准备的副本，绝不能直接指向 `.minecraft`。**
> 这是黑名单模型：发布目录下的所有文件默认进入 manifest，只有被 exclude 命中的文件才会跳过。
> 配置错误的代价是误发游戏本体、启动器文件或玩家状态。

---

## 1. 架构与行为

| 组件 | 输出 | 说明 |
| --- | --- | --- |
| `PackMan` | `PackMan.exe` | 服务端图形发布工具 |
| `PackUp` | `PackUp.exe` | 客户端自动更新器 |
| `McPack.Core` | 类库 | manifest、扫描、校验、更新逻辑 |
| `McPack.Core.Tests` | xUnit | 单元测试 + 本地 HTTP 端到端测试 |

两端共享的 manifest 结构：

```json
{
  "manifestVersion": 1,
  "packVersion": "4.1.12",
  "generatedAt": "2026-12-05T10:00:00Z",
  "files": {
    "mods/example.jar": { "sha1": "<40 位小写 hex>", "size": 12345 },
    "config/foo.toml": { "sha1": "<40 位小写 hex>", "size": 678 }
  }
}
```

- 文件路径是相对发布目录 / 游戏根目录的 POSIX 路径。
- `files` 按 ordinal 排序，JSON 字段顺序固定，因此同一内容重复生成时是字节稳定的。
- 当 `packVersion` 和文件集合完全没变时，PackMan 会复用旧 `generatedAt`；内容或版本变化时才写入新时间。
- manifest 不包含下载基址。客户端把设置中的 manifest 地址去掉最后一段文件名后作为下载基址，方便以后换镜像或 CDN。

---

## 2. 客户端设置：manifest 地址与目标目录

PackUp 的设置保存在 exe 同目录的：

```text
packup.settings.json
```

文件内容示例：

```json
{
  "manifestUrl": "https://cdn.example.com/mcpack/manifest.json",
  "targetDirectory": ".minecraft\\versions\\Prominence"
}
```

`targetDirectory` 可以填绝对路径，也可以填相对路径；相对路径以 **PackUp.exe 所在目录**为基准，并在保存时保留相对写法。例如把 exe 放在整合包根目录、配置成 `.minecraft\versions\Prominence`，运行时就会更新 `<exe目录>\.minecraft\versions\Prominence`；整个客户端目录移动或改名后仍然有效。留空表示 exe 所在目录。

使用方式：

- **首次启动**：没有配置文件、地址或目标目录无效时，PackUp 自动弹出设置窗口；保存后立即开始更新。
- **修改设置**：窗口右上角有“设置”按钮；更新失败后可直接修改并重试。
- **更新成功后窗口会自动退出**，如仍需修改，运行：

  ```powershell
  PackUp.exe --settings
  ```

  这会只打开设置窗口，保存后关闭，下次启动生效。
- 也可以提前把 `packup.settings.json` 放在 exe 同目录，随客户端一起分发。

**manifest 地址**必须是 `http` 或 `https` 绝对地址。下载基址规则：

- manifest：`https://cdn.example.com/mcpack/manifest.json`
- 文件 `mods/example.jar`：`https://cdn.example.com/mcpack/mods/example.jar`

**目标目录**：

- 可以在设置窗口中直接填写或点“浏览…”选择；
- 支持指向 `.minecraft` 本身，也支持版本隔离目录，例如 `.minecraft\versions\Prominence`；
- 留空或旧配置没有该字段时，默认使用 PackUp.exe 所在目录；
- 目录必须已经存在，且不能是磁盘根目录；
- 支持环境变量和相对路径；相对路径以 PackUp.exe 所在目录为基准，保存时保留相对写法，便于整体移动客户端目录；
- 目标目录只放游戏文件。状态、临时文件、备份和更新日志写入程序工作目录，**工作目录固定为 PackUp.exe 所在目录**；
- `packup.settings.json` 也保存在 exe 同目录。

修改地址或目标目录不需要重新编译 PackUp。manifest 本身不绑定下载基址。

---

## 3. 服务端：PackMan

### 3.1 准备发布目录

推荐按“安装到游戏根目录后的样子”准备一个专门目录，例如：

```text
D:\mcpack-release\
├─ mods\
├─ config\
├─ defaultconfigs\
├─ resourcepacks\
├─ shaderpacks\
└─ manifest.json        ← 生成后出现
```

该目录：

- **不能是 `.minecraft` 本身**；
- 不能是磁盘根目录或用户主目录（PackMan 会拒绝）；
- 不应包含 `saves/`、`logs/`、`options.txt` 等玩家状态；
- 应当是上游内容 + 汉化结果整理后的干净副本。

如果你选择了名字像 `.minecraft`，或者同时存在 `versions/`、`libraries/`、`assets/`、`runtime/` 中多个的本机游戏目录，PackMan 会弹出二次确认。确认不是“可以继续乱发”，而是用来提醒你检查——正常情况下应选择“否”。

### 3.2 生成

打开 `PackMan.exe`：

1. 选择发布目录。
2. 填写版本号。
3. 确认输出 manifest 路径（默认在发布目录下）。
4. 检查 exclude 列表。
5. 点击“生成 manifest”。

PackMan 会：

- 递归扫描发布目录，默认纳入全部普通文件；
- 用 fnmatch 风格规则排除文件；
- 自动排除正在输出的 `manifest.json` 自身；
- 并行计算 SHA-1 和大小；
- 通过“同目录临时文件 + 原子替换”写出 manifest；
- 显示纳入文件数、总大小、排除数、耗时；
- 内容未变时复用旧 `generatedAt`，保证重复生成字节稳定。

### 3.3 exclude 语法

每行一个模式，作用于“相对于发布目录的 POSIX 路径”：

- `*` 匹配任意字符，**包括 `/`**（与 Python fnmatch 一致）；
- `?` 匹配单个字符；
- 支持 `[abc]`、`[!abc]` 字符类；
- Windows 下大小写不敏感；
- 空行和以 `#` 开头的行视为注释。

因此：

- `*.bak` 会命中 `mods/x.jar.bak`
- `.git/**` 会命中 `.git/config`
- `manifest.json` 只命中根目录的同名文件
- `*.lang.bak` 和 `*.bak` 不重复；两者都保留可读性

默认 exclude 包括常见临时文件、版本控制文件、日志、存档、截图、launcher 文件、本工具自身的状态/缓存等。**请根据你的汉化工具链补充中间产物**，例如补丁工具留下的 `.orig`、`.rej`、`.bak`，以及你的翻译流水线产生的其他临时文件。

默认名单不会穷举所有模组自己的玩家数据目录。例如 `xaero/`（小地图/路径点）、`essential/`（缓存与本地配置）、`local/`、`moddata/` 是否属于整合包内容取决于你的包，请通过复查结果判断并手动补充 exclude。

### 3.4 复查（verify）

点击“重新扫描并复查”，PackMan 会重新扫描并与现有 manifest 对比，结果分为：

1. **清单有，磁盘无**
   - 文件被删除但 manifest 未重新生成，或发布不完整。
2. **哈希不一致**
   - 磁盘内容改变但 manifest 还是旧的。
3. **磁盘有，清单无**
   - 再细分：
     - **已排除**：命中 exclude，正常应主要是临时文件/玩家状态；
     - **未排除**：没命中 exclude 却没进 manifest，通常说明 manifest 过期，或该文件是新加的但没重新生成。
   - `manifest.json` 自己不会出现在这一栏。
4. **清单文件被排除规则命中**（额外提示）
   - 如果改了 exclude 后某文件会被排除，但它仍在旧 manifest 中，重新生成会把该文件从清单移除。

运营上必须养成的习惯：**每次生成后看第三类中的“未排除”与“被排除”列表**。如果“已排除”里出现了你认识的正式文件，说明 exclude 写宽了，那个文件不会被分发。

### 3.5 本地模式：对比目录并生成差异包

在 PackMan 的“本地模式”下，如果只是少量文件更新，可以不用上传整个发布目录，而是让 PackMan 对比新旧两个发布目录，生成只包含变更文件的差异包（本地模式也可以继续使用“生成 manifest”和“重新扫描并复查”）：

1. 在“发布目录”中选择新版本的发布目录。
2. 在“基准目录”中选择上一次发布（已上传到服务器）的发布目录。
3. 确认 exclude 规则（对比和生成 manifest 使用同一套规则；根目录 `manifest.json` 始终自动忽略）。
4. 点击“对比并生成差异包”，选择差异包 ZIP 的输出位置。

PackMan 会按路径、大小和 SHA-1 对比两个目录，在“差异结果”页列出：

- **新增**：只在新目录中存在；
- **修改**：同名文件大小或 SHA-1 不同；
- **删除**：只在基准目录中存在；
- **未变**：只在汇总中计数，不进入差异包。

差异包 ZIP 的根目录就是发布目录布局，包含所有**新增 + 修改**的文件；删除的文件无法放进 ZIP，会写入包内根目录的 `.mcpack-diff.json`（`deleted` 列表），该元数据文件不会被当作游戏文件。两个目录内容完全一致时不会生成差异包。

> 差异包只包含变更内容，不能像完整 ZIP 那样单独上传发布；它用于在 Docker 后台通过“导入差异包”覆盖到草稿，再发布草稿。差异包输出位置不要放在发布目录内（PackMan 会提示确认），以免压缩包本身被后续扫描分发。

### 3.6 服务器模式：直接上传并发布到服务器

在 PackMan 的“服务器模式”下，可以跳过本地基准目录和差异包文件，直接对比服务器 `latest` 并在服务器上一键发布新版本（需要服务器已有至少一个已发布版本，且当前没有未处理的草稿）。窗口顶部的模式选择会保存到本机设置，下次启动保持上次选择：

1. 填写“发布目录”（新版本内容）、“版本号”、exclude 规则，以及“服务器地址”和“管理账号 / 密码”。
   - 服务器地址例如 `http://192.168.5.177:8080`；也可以直接粘贴 `/admin` 或 `latest/manifest.json` 地址，会自动换算为服务器根地址。
   - 管理密码只保存在内存中，不会写入本机设置文件；账号会保存。
2. 点击“上传并发布到服务器”并确认。

PackMan 会：

- 通过 `GET /api/status` 获取服务器当前版本与 latest manifest 地址，下载 `latest/manifest.json`，并读取服务器的发布排除规则（`GET /api/excludes`）；
- 用“本地 exclude + 服务器排除规则”过滤后，把本地发布目录与远端 manifest 对比（新增 / 修改 / 删除 / 未变），结果显示在“差异结果”页；与服务器 latest 完全一致时不会上传；
- 把新增/修改文件与删除清单写成差异包（临时文件，上传后删除），通过 `POST /api/releases/diff?version=<版本号>` 上传并发布；
- 服务器会以当前 `latest` 为基准创建草稿工作目录、覆盖差异包内容、应用删除清单，按当前排除规则重新生成 manifest，再把旧 `latest` 归档到 `overrides/<旧版本号>/`、换入新版本并记录变更明细。任何一步失败都不会改动当前 `latest`，也不会留下草稿。

发布成功后窗口会显示服务器端的新增 / 更新 / 删除 / 未变统计，以及差异包覆盖、删除和跳过的数量。

### 3.7 上传

发布目录和 manifest 一起上传到静态 HTTP(S) 服务器。客户端只下载 manifest 中列出的文件；manifest 本身不在清单里，但必须实际可访问。

建议：

- 使用 HTTPS；
- 确保 CDN / 反向代理不会长期缓存旧 manifest；
- PackUp 请求会带 `Cache-Control: no-cache`，但最终仍应正确配置缓存策略；
- 上传后先用浏览器直接访问 manifest 和随机一个文件，确认 200。

### 3.8 Docker + nginx 版本管理后台

仓库提供 Docker 部署：nginx 提供公开静态文件，ASP.NET Core 后台提供上传/版本管理页面和 API。发布镜像为 [`a757814283/mcpackupdater`](https://hub.docker.com/r/a757814283/mcpackupdater)，该镜像同时包含管理后台和 `/overrides` 静态文件，可单容器运行。

目录：

```text
docker-compose.yml            生产：nginx + manager（可构建或使用 Docker Hub 镜像）
docker-compose.hub.yml        直接使用 Docker Hub 镜像（单容器，最快启动）
docker-compose.local.yml      本地/离线 fallback：仅 manager（后台同时直接提供 /overrides）
deploy/manager.Dockerfile     生产 manager 镜像
deploy/manager-local.Dockerfile 本地 fallback 镜像
deploy/nginx/default.conf     nginx 配置
.env.example                  管理账号、端口、数据路径、上传限制
```

> 如果 fork 了本项目，可在 `.env` 中设置 `MCPACK_IMAGE` 指向自己的镜像，`docker-compose.yml` 和 `docker-compose.hub.yml` 都会使用该变量。

最快启动（Docker Hub 镜像，单容器，后台直接提供 `/admin` 和 `/overrides`）：

```powershell
Copy-Item .env.example .env
# 修改 .env 中的 MCPACK_ADMIN_PASSWORD
docker compose -f docker-compose.hub.yml up -d
```

从源码构建（生产 nginx 版）：

```powershell
Copy-Item .env.example .env
# 修改 .env 中的 MCPACK_ADMIN_PASSWORD
docker compose up -d --build
```

如果 Docker Hub 镜像拉取不可用，可以改用不依赖公网基础镜像的单容器本地 fallback：

```powershell
docker compose -f docker-compose.yml -f docker-compose.local.yml up -d --build
```

主要地址：

- 管理后台：`http://<host>:8080/admin/`，使用 `.env` 中的 `MCPACK_ADMIN_USERNAME` / `MCPACK_ADMIN_PASSWORD`（HTTP Basic 认证）。
- 最新 manifest：`http://<host>:8080/overrides/latest/manifest.json`
- 归档版本：`http://<host>:8080/overrides/<版本号>/manifest.json`

发布流程：

1. 在后台填写新版本号，上传 ZIP。ZIP 根目录就是最新 `latest` 的内容；不要包一层无意义的目录。
2. 后台先解压到隐藏 staging，应用后台的排除规则生成新的 `manifest.json`，并和旧 latest 的 manifest 对比，记录新增/更新/删除/未变文件。
3. 当前 latest 整体移动到 `overrides/<旧版本号>/`，新版本移动到 `overrides/latest/`。
4. 每次更新记录保存到后台状态目录，页面可查看变更详情。

草稿编辑流程（服务端直接改文件，无需上传 ZIP）：

1. 在“草稿文件管理”面板点击“从当前版本创建草稿”，后台把 `latest/` 完整复制为 `overrides/.mcpack-draft/`（隐藏、不公开）。
2. 在草稿面板中浏览目录、上传/覆盖文件、新建文件夹、删除文件；改动只发生在草稿里，当前 `latest` 不受影响。
3. 填写新版本号并点击“发布草稿”：后台按当前排除规则重新生成草稿的 `manifest.json`，把当前 latest 归档到 `overrides/<旧版本号>/`，草稿目录整体换入 `overrides/latest/`，并记录与 ZIP 发布相同的变更明细。
4. 发布成功或点击“丢弃草稿”后草稿目录删除。草稿存在期间，ZIP 发布、重新生成 latest manifest 与版本回滚都会被拒绝，避免草稿基于过期内容发布。

差异包导入流程（增量发布，配合 PackMan 生成的差异包）：

1. 在“草稿文件管理”面板的“导入差异包”区域选择 PackMan 生成的差异包 ZIP，点击“导入到草稿”。
2. 当前没有草稿时，后台先把 `latest/` 完整复制为草稿（与“从当前版本创建草稿”相同）；已有草稿时直接合并到现有草稿。
3. 后台把差异包内的文件覆盖到草稿：草稿中不存在的路径计为新增，已存在的同路径文件被覆盖；根目录 `manifest.json` 不会从压缩包覆盖。
4. 读取包内根目录的 `.mcpack-diff.json`：其中的 `deleted` 列表会从草稿中删除对应文件（不存在则跳过并计数）；元数据文件本身不写入草稿。
5. 导入完成后在草稿面板检查文件，填写新版本号并点击“发布草稿”，流程与普通草稿发布相同。

导入只改动草稿，不会影响当前 `latest`；导入后仍需通过“发布草稿”归档旧版本并生成新 manifest。

版本回滚：

- 版本历史中点击非当前版本号（或该行的“回滚”按钮）即可把归档版本恢复为 latest。当前 latest 会按自己的版本号归档，所选版本目录换入 `latest/`，然后按当前排除规则重新生成 manifest。
- 回滚不会删除任何版本；操作完成后两个版本在历史中互换“当前 / 已归档”状态。
- 当前有草稿时禁止回滚；如需回滚，先发布或丢弃草稿。

排除规则与手动刷新 manifest：

- 管理页新增“发布排除规则”面板。每行一个 fnmatch 模式，作用于相对 `latest` 的 POSIX 路径；`*` 可以跨目录，空行和 `#` 注释会被忽略。规则保存到 `manager-state/excludes.txt`（不公开，持久化）。
- 首次启动会写入一组默认规则，主要覆盖玩家本地客户端配置（例如 `config/sodium-options.json`、`config/iris.properties`、`config/jade/usernamecache.json` 等）。这些文件仍在 `latest` 和归档目录中，但不会进入 manifest，PackUp 不会下载或覆盖它们。
- 发布新版本时自动应用当前规则。修改规则后，点击“重新生成 latest manifest”（`POST /api/latest/manifest`），后台会按当前规则重新扫描 `latest`、重写 `manifest.json`，并更新当前版本的受管文件数和大小；版本号保持不变，不归档、不产生新的版本记录。规则本身通过 `GET/PUT /api/excludes` 读写。
- 从 manifest 移除的文件会按 PackUp 的条件删除规则处理：本地未被玩家修改过的文件会删除（删除前备份），玩家改过的会保留并记录警告。
- 手动重建同样只会写 manifest，不会删除 `latest` 中已存在的文件（包括被排除的文件）。

数据目录：

```text
overrides/
├─ latest/                 当前版本（含 manifest.json）
├─ .mcpack-draft/          正在编辑的草稿（存在时才有，不公开）
├─ 1.0.3/                  旧版本归档（含旧 manifest.json）
└─ ...
manager-state/             后台 state.json、draft.json、excludes.txt、变更记录、上传临时文件（不公开）
```

Docker Compose 默认把这两者放在仓库下的 `./data/overrides` 与 `./data/state`，可在 `.env` 中用 `MCPACK_OVERRIDES_DIR` / `MCPACK_STATE_DIR` 修改。**不要把数据目录放在 `dist/` 下**：`build/publish.ps1` 等发布流程会更新该目录，可能让正在运行的容器挂载到已删除的路径。

- 首次启动时，如果 `latest/` 不存在，后台会把 `overrides/` 当前扁平内容迁移进 `latest/`，并从现有 manifest 读取当前版本。
- nginx 对 `/overrides/latest/` 禁用缓存；归档版本可以长期缓存。
- nginx 与 Kestrel 只隐藏 `/overrides/.mcpack-*` 后台保留目录（staging、草稿、上传临时文件）；合法的点文件（例如 `config/xxx/.data.json`）必须能下载。不要添加通用的 `location ~ /\. { deny all; }`；如果前面还有独立反向代理，也要为 `/overrides/` 放行隐藏文件。
- 后台状态目录不挂载给 nginx。
- 上传上限默认 8 GiB；若调整 `MCPACK_MAX_UPLOAD_BYTES`，同时调整 nginx 的 `client_max_body_size`。
- 后台只能通过 HTTP Basic 管理账号访问；生产环境建议在前面加 HTTPS。
- 管理端可以删除归档版本（当前 latest 不可删除），删除会同时移除版本目录、manifest 和变更记录；点击版本号可回滚到该归档版本。
- 草稿文件管理通过 `GET/POST/DELETE /api/draft`、`GET/PUT/DELETE /api/draft/files`、`POST /api/draft/folders`、`POST /api/draft/import`、`POST /api/draft/publish` 操作；回滚通过 `POST /api/releases/<版本号>/rollback`。所有写请求仍需 `X-McPack-Admin: 1` 请求头（页面会自动带上）。其中 `POST /api/draft/import` 接受 PackMan 差异包 ZIP 作为请求体，返回新增/覆盖更新/删除统计和导入后的草稿状态。
- 差异包直接发布通过 `POST /api/releases/diff?version=<版本号>`：请求体为 PackMan 差异包 ZIP，服务器基于当前 `latest` 复制工作目录、覆盖差异包并应用删除清单，重新生成 manifest 后直接归档旧版本并发布，返回变更摘要与差异包应用统计（`changes` / `import`）。存在未处理草稿或版本号冲突时返回 409。
- 如果某个文件 404：先确认 PackUp 设置中的 manifest URL 是 `.../overrides/latest/manifest.json`，再检查前置 Nginx/SWAG 是否全局拦截了点文件。
- Unraid 应用模板位于 `unraid/mcpackupdater.xml`，对应单容器镜像 `a757814283/mcpackupdater:latest`；安装说明见 `unraid/README.md`。

---

## 4. 客户端：PackUp

### 4.1 部署位置

PackUp.exe 可以放在任意可写目录，不必与游戏目录同级。它更新的**目标目录**在设置中指定：

- 默认目标目录 = PackUp.exe 所在目录；
- 可以改成官方 `.minecraft`、HMCL 实例目录、`.minecraft\versions\Prominence` 这样的版本目录，或其他整合包目录；
- 目标目录只放游戏文件；状态、临时文件、备份和日志写入 exe 所在的工作目录；
- 配置文件 `packup.settings.json` 始终在 exe 同目录；
- 目标目录必须已存在，并且不能是磁盘根目录；
- 如果使用默认目标，就把 exe 放在游戏目录根部（和 `mods/`、`config/`、`shaders/` 同一层）。

程序启动时会把进程工作目录设置为 exe 所在目录。状态文件记录了它所属的目标目录；如果之后修改目标目录，旧状态不会用于新目录的条件删除，避免误删。

推荐分发布局（exe 和 `.minecraft` 放在同一层）：

```text
Client\
├─ PackUp.exe
├─ packup.settings.json     targetDirectory = .minecraft\versions\Prominence
└─ .minecraft\
   └─ versions\Prominence\  游戏文件更新到这里
```

在设置窗口中填写 `.minecraft\versions\Prominence` 并保存后，配置文件中保留的就是这个相对路径；点击“浏览…”选择 exe 目录下的子目录也会自动转成相对路径。选择 exe 目录之外的目录或使用 `%APPDATA%` 等环境变量时，则保留绝对路径/环境变量写法。

例如 HMCL 自定义实例可以填绝对路径，或使用基于 exe 目录的相对路径。

官方启动器默认游戏目录是 `%APPDATA%\.minecraft`；第三方启动器可能是独立的实例目录。目标目录必须已存在且不能是磁盘根目录。

### 4.2 启动过程

双击 `PackUp.exe`：

1. 读取 `packup.settings.json` 中的 manifest 地址和目标目录；缺失或无效时自动打开设置窗口，保存后继续。
2. 检查 Minecraft 客户端 Java 进程：优先按命令行识别真实游戏，不会把 HMCL 等启动器本身当成游戏；有游戏运行则提示先关闭。
3. 下载服务器 manifest（超时、重试、指数退避）。
4. 严格校验 JSON 结构和所有路径合法性；任何非法路径立即整体中止。
5. 读取本地 `.mcpack_state.json` 作为上次安装基线。
6. 逐个校验本地受管文件：
   - 缺失 → 下载；
   - 大小或 SHA-1 不一致 → 重新下载；
   - 完全一致 → 跳过。
7. 将需要下载的文件并发下载到 `.mcpack_tmp` 下的临时目录，逐个校验 SHA-1 和大小。
   **只有全部下载成功，才开始应用。**
8. 对服务器已移除的文件做条件删除：
   - 本地不存在：跳过；
   - 本地哈希与上次安装状态一致：删除前备份，再删除；
   - 本地被玩家改过：保留并记录警告。
9. 对新增/更新文件：
   - 先复制到目标目录的临时名；
   - 再 `File.Move(..., overwrite: true)` 原子替换。
10. 全部应用成功后，原子写入新的 `.mcpack_state.json`。
11. 成功后自动退出。

更新失败时窗口保留，右上角“设置”按钮可继续使用；也可以重启并带参数 `--settings` 修改地址。

如果下载失败、写入失败或状态写入失败：

- 不更新状态文件；
- 窗口保留，显示错误、日志路径和“重试 / 退出”按钮；
- 退出时不会执行任何“再清理一次”的额外动作。

### 4.3 受管文件是服务器权威

这一点与“条件删除”不矛盾，但很重要：

- **仍在服务器清单里的文件**：本地被删了、改了，PackUp 会在下次启动时修复/覆盖；
- **服务器已经不再分发的文件**：只有在本地哈希仍等于上次安装记录时才删除；玩家改过就保留并警告。

这意味着：

- 玩家自己能改的配置，应该通过服务端 exclude 排除，或者不要放在受管目录；
- 如果希望玩家保留改过的 `config/xxx`，请在发布目录中排除它，或接受每次启动被覆盖；
- PackUp 不删除 manifest 之外的文件。玩家自己的存档、额外资源包、其他 mods 等不会被“清空目录”式清除。

### 4.4 运行产物

`packup.settings.json`、状态、临时文件、备份和日志都在 PackUp.exe 所在的工作目录；**目标目录只放游戏文件**：

| 路径 | 位置 | 作用 |
| --- | --- | --- |
| `packup.settings.json` | 工作目录 | manifest 地址和目标目录设置 |
| `.mcpack_state.json` | 工作目录 | 上次成功安装的 manifest |
| `.mcpack_state.json.target` | 工作目录 | 状态所属的目标目录，防止换目标后误删 |
| `.mcpack_tmp\` | 工作目录 | 下载暂存目录，每次运行清理自己的子目录 |
| `.mcpack_backup\<时间>\` | 工作目录 | 条件删除前的文件备份 |
| `.mcpack_logs\update-<时间>.log` | 工作目录 | 本次更新的摘要日志：阶段开始/完成、重试、警告和错误，不逐文件记录进度 |
| `.mcpack_logs\unhandled-<时间>.log` | 工作目录 | 程序级未处理异常日志 |

这些 `.mcpack_*` 路径和设置文件在服务端默认 exclude 中，避免被误发。备份目录不会自动清理；如占用空间，可手动清理旧目录。

日志为高频更新场景做了压缩：**不逐文件记录校验/下载/写入进度**（界面仍会实时显示），只记录阶段开始与完成、重试、警告和错误；每次运行通常只有几十行、几 KB。`.mcpack_logs` 只保留最近 10 个 `update-*` / `unhandled-*` 日志，单个日志达到 1 MB 后会写入一条截断说明并停止追加。更新过程中窗口会显示已处理文件数和下载大小；成功自动退出前也会显示本次更新文件数/总更新大小，并写入日志。

### 4.5 单实例与退出

PackUp 使用 Windows 命名互斥量防止重复启动。更新成功时窗口关闭、进程正常退出；失败时窗口保留给玩家查看和重试。

如果你用外部启动器等待 PackUp 结束：只能在成功自动退出后接力启动游戏；不要假设失败窗口也会自动关闭。

---

## 5. 安全模型

### 5.1 路径合法性

客户端完全信任 manifest 的“目录范围”，不做业务目录白名单。它只拒绝会导致文件写到目标根目录之外、或映射到非预期文件的路径：

- 非空；
- 相对路径；
- 只用 `/`；
- 不以 `/` 开头或结尾；
- 不含空段、`.`、`..`；
- 不含盘符、冒号、反斜杠、控制字符和其他 Windows 非法字符；
- 不含以点/空格结尾的路径段、Windows 保留设备名（`CON`、`NUL`、`COM1` 等）；
- 不存在仅大小写不同的重复路径（Windows 会映射到同一个文件）。

任何违规都会让 `ManifestJson.Deserialize` 抛出包含全部违规路径的异常，客户端的更新流程在下载和落盘之前中止。

### 5.2 信任边界

manifest 的内容来自你控制的服务器：

- 请使用 HTTPS；
- 请保护静态服务器和发布流水线不被篡改；
- 当前版本**没有 manifest 数字签名**。能篡改服务器内容的人可以让客户端覆盖游戏目录下合法路径中的文件（仍不能跳出目录）。如需强安全保证，建议后续增加签名/公钥校验。

### 5.3 不触碰的内容

- manifest 之外的文件不会被删除或覆盖；
- 服务端发布目录中的玩家状态应通过 exclude 排除；
- 客户端不会扫描并清理整个游戏目录。

---

## 6. 构建、运行、测试

环境：Windows 10/11 + .NET 9 SDK。

```powershell
dotnet build .\MCPackUpdater.sln
dotnet test .\tests\McPack.Core.Tests\McPack.Core.Tests.csproj
```

运行（开发）：

```powershell
dotnet run --project .\PackMan\PackMan.csproj
dotnet run --project .\PackUp\PackUp.csproj
```

测试覆盖：

- 路径遍历 / 盘符 / 反斜杠 / 空段 / 尾随点空格 / 保留设备名 / 大小写冲突；
- manifest 严格解析、稳定序列化、非法字段；
- exclude fnmatch 语义；
- 服务端扫描、自动排除输出 manifest、verify 三类差异、generatedAt 复用；
- 客户端设置文件读写、损坏配置、地址校验、相对目标目录解析与持久化；
- 客户端端到端：首次安装、删除本地文件、修改本地文件、服务端删除、玩家修改后保留、条件删除备份、下载失败不落状态、dry-run、force、HTTP 5xx 重试、非法路径（URL 中的中文、空格、`#`、`%`）；
- 差异包端到端：PackMan 等价流程生成差异包 → 服务端草稿导入 / 差异包直接发布 → 发布后 `latest` 与目标目录逐文件一致性及 manifest 校验；
- 远端 manifest 对比（服务器 latest manifest 与本地目录差异）以及管理客户端请求头、差异发布响应解析与错误信息处理。

当前测试数量：**163 个**。

> 本机可能有错误的 `MSBuildSDKsPath` 环境变量（例如指向另一个 SDK 的 scoop 路径）。
> 如果 `dotnet build` 报 `MSB4062` 或找不到 `Microsoft.NET.Build.Tasks`，先在当前 PowerShell 中执行：
>
> ```powershell
> Remove-Item Env:MSBuildSDKsPath -ErrorAction SilentlyContinue
> ```
>
> `build/publish.ps1` 会自动清理该变量。

### 发布单文件 exe（自包含 / 最小版）

```powershell
powershell -ExecutionPolicy Bypass -File .\build\publish.ps1
```

产生：

```text
dist\PackUp\PackUp.exe             win-x64 自包含单文件，约 57 MB，玩家无需安装 .NET
dist\PackUp-minimal\PackUp.exe     框架依赖单文件，约 0.6 MB，需要 .NET 9 Desktop Runtime (x64)
dist\PackMan\PackMan.exe           win-x64 自包含单文件
```

**最小分发**：优先使用 `dist\PackUp-minimal\PackUp.exe`。它只有约 0.6 MB，但目标电脑必须安装 [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0)；未安装时 Windows 会在启动时提示下载。
**免运行库分发**：使用 `dist\PackUp\PackUp.exe`，体积约 57 MB，但任何 Windows x64 电脑双击即可运行。

> WPF 不支持 `PublishTrimmed`（会报 `NETSDK1168`），因此自包含单文件无法再进一步裁剪。发布脚本已经启用单文件压缩，并只保留中英文卫星资源（`SatelliteResourceLanguages=zh-Hans;en`），这已是官方支持范围内较小的自包含体积；真正“最小”的方案就是上面的框架依赖版。

两个 PackUp 版本功能完全相同。PackUp 的服务器地址不再编译进 exe，发布后由 UI 配置，或在分发前把 `packup.settings.json` 和 exe 放在一起（`targetDirectory` 可以直接写相对路径 `.minecraft\\versions\\Prominence`）。

---

## 7. 发版 checklist

1. 从上游拉取新版本，按你的流程应用汉化。
2. 将**只应交付**的内容整理进发布目录；清理临时文件、备份、日志、玩家状态。
3. 检查 exclude：
   - 汉化工具产生的 `.orig`、`.rej`、`.bak` 等是否覆盖；
   - 本次是否换了新工具，旧规则是否漏项；
   - 是否有玩家可改配置需要排除。
4. 更新版本号，运行 PackMan 生成 manifest。
5. 运行“重新扫描并复查”：
   - 重点看“未排除”的磁盘新增文件；
   - 重点看“已排除”中是否出现正式文件；
   - 关注“清单文件被排除规则命中”的提示。
6. 上传 manifest 和发布目录内容，确认 URL 可访问、缓存配置正确。小版本更新可以改用 PackMan 差异包 + 后台“导入差异包”到草稿再发布，无需上传完整 ZIP。
7. 用干净客户端目录测试首次全量更新。
8. 用已安装旧版本的客户端测试增量更新、服务端删除和条件保留。
9. 检查 `.mcpack_logs`，确认没有失败和意外警告。

运营提醒：

- **exclude 必须覆盖汉化流程的中间产物。**
- **每次生成后都要看 PackMan 复查结果中的“磁盘有、清单无”列表。**

---

## 8. 常见问题

### PackUp 一闪就没了？

更新成功或被判定为已是最新版本时会直接退出，这是预期行为。失败时会保留窗口并显示日志路径。

### 我改了 `config` 里的设置，下次启动又被改回去了？

该文件仍在服务器 manifest 中，属于受管文件；PackUp 会按服务器内容修复它。可以让服务端 exclude 该文件，或改由玩家自行管理。

### 服务端删除了一个文件，客户端会删除吗？

只有在本地文件仍与上次安装的 SHA-1 一致时才删除；玩家改过就保留并警告。删除前默认还会备份到 `.mcpack_backup`。

### 为什么我的发布目录被拒绝？

PackMan 拒绝磁盘根目录和当前用户主目录，并对疑似 `.minecraft` 目录二次确认。请换用专门准备的发布目录。

### 为什么进入 manifest 的文件数和目录里看到的不一样？

manifest 只记录文件；空目录不会出现。exclude 命中的文件、正在输出的 manifest 自身不会进入。

### 更新请求总是 404？

确认设置中的 manifest 地址指向实际文件，并且下载路径相对于 manifest 所在目录存在。CDN 路径大小写和 URL 编码也可能影响访问。

### 如何换服务器、镜像或目标目录？

运行 `PackUp.exe --settings`，或点击主界面右上角“设置”，修改地址/目标目录并保存；不需要重新编译。manifest 本身不绑定下载基址。

### 配置文件在哪里？

`packup.settings.json` 位于 `PackUp.exe` 同目录。删除它后下次启动会重新弹出设置窗口。目标目录必须已存在，不能是磁盘根目录。状态/临时/备份/日志也都在这个工作目录，不写进目标版本目录。

### 客户端提示检测到 Java 进程，但我没有开游戏？

PackUp 优先读取 `java`/`javaw` 进程的命令行，只识别 Minecraft 客户端特征，不会把 HMCL 等启动器本身当成游戏。
如果 WMI 不可用，才退回到“带窗口且标题不像启动器”的判断。仍被误报时，可以关闭对应的 Java GUI 程序，或查看日志中列出的 PID。

### 为什么第一次启动很慢？

PackUp 会校验所有受管本地文件的 SHA-1，保证缺失或损坏的文件被修复。之后每次启动也会校验，这是“文件完整、可自我修复”的代价。

### 程序没有数字签名，杀软报警怎么办？

自构建 exe 常见此问题。正式分发建议使用 Windows 代码签名证书签名 `PackUp.exe`，并在玩家说明中给出校验值。

---

## 9. 项目结构

```text
MCPackUpdater.sln
LICENSE                      MIT 许可证
CONTRIBUTING.md              贡献指南
PackUp\                      PackUp 客户端 WPF
PackMan\                     PackMan 服务端 WPF
src\McPack.Core\             共享核心
src\McPack.ReleaseServer\    Docker 发布管理后台
tests\McPack.Core.Tests\     xUnit 单元/端到端测试
build\publish.ps1            自包含单文件发布脚本
deploy\                      Dockerfile / nginx 配置
docker-compose.yml           nginx 生产部署（构建或 Docker Hub 镜像）
docker-compose.hub.yml       Docker Hub 单容器快速启动
docker-compose.local.yml     单容器 fallback
tools\DevStaticServer\       本地静态测试服务（开发用）
examples\release_client\     演示发布目录
unraid\                      Unraid 应用模板
docs\dockerhub.md            Docker Hub 仓库简介（可直接粘贴到 Hub）
.github\workflows\           CI / Docker Hub / Release 自动化
```

PackMan 的服务器工具界面设置保存在：

```text
%LOCALAPPDATA%\MCPackUpdater\settings.json
```

PackUp 的客户端设置保存在 exe 同目录：

```text
packup.settings.json
```

其中包含 manifest 地址和目标游戏目录；实际更新、状态、备份和更新日志写入目标目录。

---
