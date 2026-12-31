> Linux 新部署直接使用发布包所在目录；运行配置在 `config/`，服务器生产配置在 `app/appsettings.Production.json`（与 `appsettings.json` 同目录），数据在 `data/`，备份在 `backups/`。目录说明、升级及旧部署迁移/清理见 [LAYOUT.md](LAYOUT.md)。本文中的 `/opt/monoflow` 为旧布局示例，新部署请替换为实际安装目录。

# Windows / Linux 发布与部署

发布目标为 **.NET 8、Windows x64 / Linux x64、框架依赖**。目标机器安装 **ASP.NET Core 8 Runtime**，无需 SDK。开发目标仍为 .NET 10；发布使用 SDK 10.0.401、独立 net8.0 构建目录及锁文件。

脚本按自身位置定位项目，不依赖当前工作目录；可用 `--project /项目根目录` 指定项目。Linux 部署入口自动定位发布目录，也可用 `--package /发布目录` 指定。启停脚本管理固定 systemd 服务。

## 1. 发布

Mac 可双击对应 `.command`；Mac / Linux 终端也可使用共同入口：

```bash
./scripts/publish-linux-x64.command
./scripts/publish-windows-x64.command
# 一次生成两个平台
./scripts/publish.sh all --no-open --no-pause
# 不附带本地 OCR / Embedding 模型
./scripts/publish.sh linux-x64 --without-models --no-open --no-pause
```

固定输出到 `artifacts/publish/linux-x64/` 和 `artifacts/publish/win-x64/`。每次构建成功后覆盖对应目录并清除旧文件，失败保留该平台上次成功的结果；不生成压缩包或时间戳目录。`--output` 可指定输出根目录。构建期间使用的临时目录会清理，构建缓存和最新日志分别保存在 `artifacts/build-net8/<平台>/`、`artifacts/logs/publish-<平台>.log`。

每个目录包含 `app/`、`scripts/`、`release.json` 和 `files.sha256`。Linux 附带部署、管理、卸载、备份和恢复入口；Windows 附带 `run-windows.cmd` 和 `restore-windows.ps1`。程序版本由根目录 `Directory.Build.props` 定义，发布元数据 `appVersion` 为 `1.0`。`version` 保留 14 位 UTC 构建编号，用于核对部署与区分同一版本的不同构建。

默认复制本地 OCR / Embedding 模型到 `app/models/`；`--without-models` 生成的目录不含模型，也会清除上次输出中的模型。发布结果移除 Development / Local / Production 配置覆盖文件，不包含开发数据库、凭据、密钥或 `.runtime/dev.env`。本地固定输出目录用于构建交付，下次发布会覆盖，不能在其中保存运行数据或生产配置。复制到服务器的完整包则可作为最终安装目录，按下文部署。

脚本优先使用项目 `.runtime/dotnet`；缺少 SDK 10.0.401 时从 Microsoft 官方安装脚本安装到项目目录。网络须能访问 NuGet 和 Microsoft 下载服务。

升级 NuGet 依赖时，除默认 `packages.lock.json` 外，也要同步各项目的 `packages.net8.0.lock.json`，随后按发布入口验证；默认 net10.0 还原成功不能替代 net8.0 发布验证。可在项目根目录更新发布锁文件：

```bash
./.runtime/dotnet/dotnet restore tests/MonoFlow.Tests/MonoFlow.Tests.csproj -m:1 \
  -p:MonoFlowTargetFramework=net8.0 -p:MonoFlowBuildRoot="$PWD/artifacts/build-net8/lock-refresh" \
  -p:RestoreLockedMode=false --force-evaluate
```

此处不要加 `-r`，以保留 Linux 和 Windows 两个平台的锁定依赖。

核对并提交锁文件变更；正式发布继续保留 `RestoreLockedMode=true`，不在发布脚本中自动重算依赖。

### Windows 运行

复制整个 `win-x64/` 到 Windows，准备 ASP.NET Core 8 Runtime、PostgreSQL 18 / pgvector 与数据库连接。生产配置放入目标机器的环境变量或 `app/appsettings.Production.json`；数据库、附件、密钥和备份放在程序目录之外。

在 Windows 终端使用同一入口执行迁移、首次管理员初始化及启动（初始化前提供 `MONOFLOW_ADMIN_LOGIN`、`MONOFLOW_ADMIN_PASSWORD`）：

```bat
scripts\run-windows.cmd --migrate
scripts\run-windows.cmd --bootstrap
scripts\run-windows.cmd
```

已有用户无需执行 `--bootstrap`。监听地址、HTTPS 入口及 Windows 服务 / IIS 托管由部署环境配置。恢复说明见 [数据恢复](RECOVERY.md)。

## 2. Linux 上传与首次部署

支持以下运行 systemd 的 x86_64 主机，按 `/etc/os-release` 自动选择安装方式：

| 系统 | PostgreSQL 18 / pgvector 安装方式 |
| --- | --- |
| Alibaba Cloud Linux 3 | PGDG EL8 RPM，优先阿里云镜像、官方源备用 |
| Rocky Linux 9 | PGDG EL9 RPM |
| Ubuntu 24.04 LTS | PGDG APT，`noble-pgdg` 仓库 |

三种系统使用相同的数据目录、服务名和管理命令。其他版本安装时停止；`--check` 仍可只读检查。

上传整个 `artifacts/publish/linux-x64/` 目录，保留内部结构；在服务器进入该目录执行：

```bash
sha256sum -c files.sha256
sudo bash ./scripts/deploy-linux.sh
```

### 安装目录示例

以下两个例子任选一个，均用于首次安装。以 `/srv/monoflow` 为最终安装目录；可替换为自己的独立目录，例如 `/var/www/erp.example.com/monoflow`。目录名称不要含空格或中文，也不要放在 `/root`、`/home` 下。nginx 只反向代理应用，不要把安装目录作为静态文件目录对外开放。

**例一：发布包放在哪里，就安装在哪里。** 将完整发布包的内容上传到 `/srv/monoflow`，确认该目录直接包含 `app/`、`scripts/`、`release.json` 和 `files.sha256`，然后执行：

```bash
cd /srv/monoflow
sudo bash scripts/deploy-linux.sh
```

**例二：上传目录和安装目录分开。** 假设完整发布包已上传到 `/srv/monoflow-upload/linux-x64`，先创建最终目录，再通过 `--root` 指定：

```bash
sudo mkdir -p /srv/monoflow
sudo bash /srv/monoflow-upload/linux-x64/scripts/deploy-linux.sh \
  --package /srv/monoflow-upload/linux-x64 \
  --root /srv/monoflow
```

**上面两种命令默认使用自签证书，不会自动申请或切换正式证书。** 首次部署需要 Let’s Encrypt 时，在所选部署命令后追加 `--tls acme --tls-email 你的实际联系邮箱`；已经部署的站点使用下面「HTTPS 和访问」中的证书切换命令，无需重新安装应用。

部署后，程序与服务器生产配置在 `/srv/monoflow/app`（`appsettings.json` 旁为 `appsettings.Production.json`），运行环境、证书与端口记录在 `/srv/monoflow/config`，数据库、附件和密钥在 `/srv/monoflow/data`，备份在 `/srv/monoflow/backups`。`--package` 指定发布包来源，`--root` 指定安装位置；省略 `--root` 就使用发布包所在目录。无需修改脚本中的路径；手改已发布的脚本会触发哈希校验失败。

**后续升级：** 新版完整发布包上传到单独目录，不要覆盖运行中的 `app/`。从已安装的管理入口更新：

```bash
sudo bash /srv/monoflow/scripts/manage-linux.sh update \
  --package /srv/monoflow-upload/linux-x64
```

升级保留 `config/`、`data/`、`app/appsettings.Production.json` 和备份。已安装之后，不能只换 `--root` 就把旧数据库迁到新目录；现有 `/opt/monoflow` 部署的升级、迁移及清理顺序见 [LAYOUT.md](LAYOUT.md)。

仅更新应用时，也支持停服务、备份后覆盖完整 `app/`，再运行 `manage-linux.sh start`；覆盖前必须把 `app/appsettings.Production.json` 复制到 `app/` 之外，覆盖后放回并设为 `root:monoflow 640`，否则应用会因缺少数据库连接无法启动。更推荐用 `manage-linux.sh update`，它会自动保留该文件。普通启动自动执行尚未应用的 DbUp 迁移；恢复维护期间只校验数据库版本。服务器配置、数据、附件、密钥和备份须保留；运行时或服务配置变化仍通过 `update` 更新。

首次运行输入访问域名或公网 IPv4，以及至少 12 位的初始管理员密码，账号默认 `admin`。可预先提供访问名称：

```bash
sudo env MONOFLOW_SERVER_NAME=erp.example.com ./scripts/deploy-linux.sh
```

不建议把密码写进命令行 / shell history；交互输入不回显，初始化临时文件仅 root 可读并在执行后删除。无人值守环境可由受控环境注入 `MONOFLOW_ADMIN_LOGIN` / `MONOFLOW_ADMIN_PASSWORD`；已有用户不会重复初始化。

脚本执行：

1. 核对 Linux / CPU、完整发布包与哈希，取得部署互斥锁。
2. 安装所需系统依赖，并按"已满足要求的不再下一份"确定 .NET 运行时：已有专用副本 `<安装根>/dotnet8` 优先，其次 `MONOFLOW_DOTNET` 显式指定，再次机器上已有且带 `Microsoft.AspNetCore.App 8.x` 的系统 `dotnet`，都没有才用 `dot.net` 安装专用副本。实际使用哪一个写入 `<安装根>/config/dotnet`（旧布局为 `/etc/monoflow/dotnet`），systemd 单元、`backup-linux.sh`、`restore-linux.sh` 与 `status` 都读这一份记录；`monoflow.env` 的 `DOTNET_ROOT` 随之取该运行时的目录。复用系统 dotnet 时，发行版升级可能替换它，`status` 会显示当前真正使用的路径。
3. 安装 PostgreSQL 18 与 pgvector 的签名二进制包，无需编译器。RPM 包为 `postgresql18`、`postgresql18-server`、`pgvector_18`；APT 包为 `postgresql-18`、`postgresql-client-18`、`postgresql-18-pgvector`。新装使用仓库当前版本；完整安装直接复用，应用部署不主动升级数据库程序。Ubuntu 安装期间禁止软件包创建默认集群或启动服务，结束或失败时恢复原配置。
4. 创建专用 PostgreSQL systemd 服务、数据库和普通应用角色。应用通过本机 Unix socket / peer 身份认证连接；应用角色不是超级用户。pgvector 由数据库管理账号先创建。启用 SELinux 的 RPM 系统为专用数据、socket 目录和数据库端口设置标签，不关闭 SELinux，不覆盖其他服务的端口标签。
5. 更新时停止应用，用旧应用生成一致备份，另存密钥及配置；迁移失败停止部署，不删除原库或自动回退已变更数据库。
6. 执行 `--migrate`；仅空库初始化管理员；切换版本目录，配置应用 systemd 服务。
7. 首次安装配置 nginx HTTPS 与 Blazor WebSocket 反向代理；已有站点保持 nginx 不变。核对应用及 HTTPS 健康端点。

旧版源码安装完整时继续复用，不覆盖程序或数据。旧安装不完整时停止并提示修复；不会把二进制扩展混入旧程序目录。源码下载、编译及相关环境变量已移除。数据库软件包后续更新由服务器维护流程管理。

发布脚本不会在 Mac 上安装服务器环境，也不会在没有 ECS 连接信息时远程操作服务器。

### 服务器生产配置（appsettings.Production.json）

服务器生产配置和公共 `appsettings.json` 放在同一目录，方便直接维护：

| 布局 | 文件 |
| --- | --- |
| 新安装 | `<安装根>/app/appsettings.Production.json` |
| 旧 `/opt/monoflow` 布局 | `/opt/monoflow/current/app/appsettings.Production.json` |
| Windows | `app\appsettings.Production.json` |

该文件保存数据库连接和只属于这台服务器的设置，权限为 `root:monoflow 640`；`app/` 目录为 `root:root 755`。迁移后 `monoflow.env`（root 600）只保留运行环境、存储和备份等非连接配置。应用在生产环境按 公共 `appsettings.json` → `appsettings.Production.json` → 环境变量 → 命令行 的顺序读取；程序启动时从应用内容目录（即 `appsettings.json` 所在目录）加载该文件。修改后执行 `sudo bash scripts/manage-linux.sh restart app` 生效。文件含数据库密码，不要放宽到其他用户可读。

该文件不进入发布包：`publish.sh` 发布时删除它，`deploy-linux.sh --verify-package` 发现包内存在也会拒绝。新安装由部署脚本直接生成；升级时部署脚本在切换程序目录前把当前 `app/appsettings.Production.json` 复制到新版本并重新设为 640，所以升级不会丢。定时完整备份会带上该文件及校验值；`repair-production-json.sh --apply` 的配置备份保存在 `config/before-production-json-*`。旧版本程序目录可能保留当时的副本，清理旧目录时一并处理。

已有安装尚未迁移时从安装根目录执行：

```bash
sudo bash scripts/repair-production-json.sh --check
sudo bash scripts/repair-production-json.sh --apply
```

脚本在本机按顺序查找连接，不打印密码、不重启服务：当前 `app/`、`config/` 的生产配置，`monoflow.env`，运行中的应用进程，安装目录与执行目录里的旧程序副本，`config/before-production-json-*`、升级前 `keys-before-*`、定时备份、恢复现场，以及 Linux 标准目录（`/etc/monoflow`、`/var/lib/monoflow`、`/opt/monoflow`）。找到后由 systemd 读取环境并生成 JSON；`--apply` 先备份，再写 `app/appsettings.Production.json` 并移除环境文件中的连接项，JSON 里的其他设置保留。若上述位置都没有，只有在本机 PostgreSQL socket 可用、恰好只有一个 `monoflow` 业务库且 `monoflow` 账号能登录时才重建标准连接，不猜测恢复库、不修改数据库；否则停止并列出检查位置。两处连接不同时停止，确认以环境文件为准才加 `--from-env`。当前安装的程序还没升级到“读取 app 生产配置”的版本时，可加 `--keep-env`：JSON 照常写入，环境文件暂时保留同一连接，旧程序仍可启动和升级；部署新版后再执行一次不带 `--keep-env` 的 `--apply` 清除环境连接。迁移后执行 `sudo bash scripts/manage-linux.sh restart app`。恢复流程仍通过一次原子替换环境文件切换数据库与附件目录；恢复后要收回 JSON 时，再执行 `repair-production-json.sh --apply --from-env`。完整说明见 [LAYOUT.md](LAYOUT.md)。

## 3. HTTPS 和访问

默认开启 HTTPS，生产 Cookie 不通过纯 HTTP 登录。没有正式证书时生成本实例自签证书，浏览器需手动信任；首次部署可以指定已有的域名证书：

```bash
sudo env MONOFLOW_SERVER_NAME=erp.example.com \
  MONOFLOW_TLS_CERT=/etc/ssl/monoflow/fullchain.pem \
  MONOFLOW_TLS_KEY=/etc/ssl/monoflow/private.key \
  ./scripts/deploy-linux.sh
```

证书路径必须为绝对路径且不含空格，证书 SAN 必须匹配访问名称。脚本在停服务和迁移前核对证书有效期、访问名称及私钥匹配，并保存正式证书路径供后续升级使用。nginx 使用本机 80/443；阿里云安全组另行放行 TCP 80/443。有运行中的 firewalld 时脚本仅加入 http / https 服务规则，保留其他规则。不开放 PostgreSQL 或 Kestrel 公网端口，不关闭 SELinux。

`/health/live` 与 `/health/ready` 只接受环回来源：应用侧 `LocalOnly` 授权要求 `RemoteIpAddress` 为环回，nginx 再对这两个路径 `allow 127.0.0.1; deny all`。就绪检查每次会开一条数据库连接、查迁移表并在存储根写一个探测文件，因此不对外暴露；部署脚本的两条健康检查（直连 Kestrel、以及 `--resolve` 经 nginx）都在环回上，仍然通过。附件与知识文件上传走 Blazor 电路分块流式读取，由应用侧 50 MB 上限把关；nginx 的 `client_max_body_size` 已同步为 50m，影响登录表单及 MCP 等直接 HTTP 请求；外部 Agent 的 `/mcp/files` 原始文件上传同样受应用 50 MB 限制。登录接口另有一层粗粒度防洪：`limit_req_zone` 按 `$binary_remote_addr` 30 次/分钟、按 `$server_name` 全实例 5 次/秒，命中返回 429。每 IP 阈值刻意高于应用内的 20 次/分钟，所以人工连续输错密码仍先由应用给出“账号或密码错误”与账号锁定提示，nginx 只挡绕过应用的脚本洪水；两条 zone 都写在 http 上下文（conf.d 文件顶部），放进 server 块会让 `nginx -t` 直接失败。

有域名时可使用 Let's Encrypt。域名须解析到本机，公网 80/443 须可访问。首次部署指定：

```bash
sudo ./scripts/deploy-linux.sh --tls acme --tls-email 你的联系邮箱
```

已有自签站点使用下面的命令，只配置证书，不部署程序、不操作数据库。先进入**实际安装根目录**（例如 `/srv/monoflow`；旧布局为 `/opt/monoflow`），将邮箱替换成实际联系邮箱：

```bash
sudo bash scripts/deploy-linux.sh --tls-only --tls acme --tls-email 你的实际联系邮箱
```

新版脚本依赖同目录下的 `install-layout.sh`，不能只复制一个 `deploy-linux.sh` 到任意位置运行。若脚本位于单独上传的新包中，可额外用 `--root /实际安装目录` 指定已有安装。

命令读取实际安装的 `config/`（旧布局为 `/etc/monoflow`）中已保存的域名。Certbot 的 nginx 插件临时配置 HTTP-01 验证并重载 nginx，完成后恢复配置；脚本不重写原站点配置，只把项目原有证书文件改为指向 Let's Encrypt 证书的链接。续期后自动检查并重载 nginx。应用和数据库保持运行。

自动续期支持 Ubuntu 的 `certbot.timer` 和 EPEL 的 `certbot-renew.timer`；必须确认任务已启用并运行。兼容确实能够执行的 cron，排除在 systemd 主机上被禁用的 cron。切换前运行一次 `certbot renew --dry-run`，失败时保留原证书；切换后直接连接本机 127.0.0.1，以站点域名验证 HTTPS 信任，忽略 curl 用户配置和代理；为等待 nginx 新工作进程接管，最多检查 10 次，持续失败才还原原证书。外部管理的证书路径不会被覆盖。

普通升级保留现有 nginx、域名、端口和证书；升级时显式指定 `--tls acme` 才执行证书配置。数据库恢复不调用 Certbot、不重载 nginx。自签和自备证书不自动续期；`--tls acme` 不能与自备证书路径同时使用。当前脚本的 ACME 入口只支持域名。

签发及续期机制参见 [Certbot 使用说明](https://eff-certbot.readthedocs.io/en/stable/using.html)；EPEL 包的续期单元参见 [Fedora EPEL 8 Certbot](https://packages.fedoraproject.org/pkgs/certbot/certbot/epel-8.html)。

## 4. 目录与服务

以下以新安装目录 `/srv/monoflow` 为例；旧布局的对应路径和迁移要求统一见 [安装目录说明](LAYOUT.md)。恢复切换后文件位置以当前 `Storage__Root` 为准。

| 项目 | 位置 |
| --- | --- |
| 专用运行时 / PostgreSQL 程序入口 | `/srv/monoflow/dotnet8` / `postgresql-18`；已满足要求时复用系统程序 |
| 当前程序 / 历史程序 | `/srv/monoflow/app` / `.previous-时间` |
| 统一文件存储 | `/srv/monoflow/data/files` |
| PostgreSQL 数据 / socket | `/srv/monoflow/data/postgresql-18` / `data/pg-run` |
| Cookie / 模型密钥 | `/srv/monoflow/data/keys/cookies` / `data/keys/models` |
| 手动 / 定时备份 | `/srv/monoflow/backups/manual` / `backups/scheduled` |
| 恢复任务、配置现场及恢复文件 | `/srv/monoflow/data/recovery`，当前文件可能仍被使用，不能整体清理 |
| 本机恢复控制 socket | `/run/monoflow-recovery.sock`（root:monoflow，0660） |
| 环境配置 | `/srv/monoflow/config/monoflow.env`（root 600） |
| 生产覆盖 | `/srv/monoflow/app/appsettings.Production.json`（root:monoflow 640） |
| nginx | `/etc/nginx/conf.d/monoflow.conf` |
| 管理脚本 | `/srv/monoflow/scripts/manage-linux.sh` |

```bash
sudo systemctl status monoflow monoflow-postgresql nginx
sudo journalctl -u monoflow -f
sudo journalctl -u monoflow-postgresql -f
sudo ./scripts/deploy-linux.sh --check
./scripts/deploy-linux.sh --verify-package
```

`--check` 只读安装状态；`--verify-package` 只检查发布包，也能在 Mac 上运行。默认在安装与迁移前核对全部哈希，失败时应重新发布。演练环境可用 `--allow-package-drift <包内相对路径>` 点名放行内容变化，或用 `--skip-package-verification` 跳过内容哈希；文件缺失、运行时不符和软链接仍会被拒绝，放行写入系统日志。正式部署保留完整校验。恢复复用已部署的 C# 程序，单独核对备份内容与数据库基线。

## 5. 启动、停止与管理

部署后，无论当前目录在哪，都可以运行：

```bash
sudo /srv/monoflow/scripts/manage-linux.sh start
sudo /srv/monoflow/scripts/manage-linux.sh stop
sudo /srv/monoflow/scripts/manage-linux.sh restart
/srv/monoflow/scripts/manage-linux.sh status
sudo /srv/monoflow/scripts/manage-linux.sh logs
# 启动故障诊断（只读，不输出环境文件中的密码）
sudo /srv/monoflow/scripts/manage-linux.sh diagnose
# 新版更新：调用同一部署流程，保留升级前备份
sudo /srv/monoflow/scripts/manage-linux.sh update --package /tmp/linux-x64
# 同时停止本项目的专用 PostgreSQL（等价于 stop all）
sudo /srv/monoflow/scripts/manage-linux.sh stop --with-db
# 连同数据库一起重启，按先停应用、再重启数据库的顺序
sudo /srv/monoflow/scripts/manage-linux.sh restart --with-db
# 只操作一个对象
sudo /srv/monoflow/scripts/manage-linux.sh restart db
sudo /srv/monoflow/scripts/manage-linux.sh start nginx
sudo /srv/monoflow/scripts/manage-linux.sh logs db
```

`start` 启动数据库、nginx 和应用，并等待健康端点；`stop` 默认只停应用，`--with-db` 或 `stop all` 才停专用数据库。nginx 可能承载其他站点，因此 `stop` 与 `stop app` 保留 nginx。动作后可加 `app|db|nginx|all` 指定目标：`start`/`stop`/`restart` 只操作对应 systemd 单元，`restart db` 与 `restart all` 仍按先停应用、再重启数据库、最后拉起应用的顺序并等待健康端点；`logs` 目标只影响跟踪哪个日志（`db` 同时跟踪应用与数据库）。`status` 显示发布版本、实际使用的 .NET 运行时、数据库就绪、应用健康、HTTPS 证书到期时间与续期通道（定时器运行状态、有效 cron、或明确“未运行/无自动续期”）；证书模式区分 Let's Encrypt、自备证书与自签，剩余不足 14 天或已过期会单独告警（只读，不读取私钥内容）。`diagnose` 补充近期日志、原生库依赖和系统字体数量。资料和附件预览默认只请求当前 PDF 页或当前内容段；Markdown、TXT、Word、Excel 的段落不是打印页码。服务端复用有容量上限的短期缓存，同页并发合并，关闭预览会取消请求；每次请求仍检查原件权限。完整预览和打印才下载 Office 原件并使用浏览器还原排版，模板样张校对继续使用完整排版，复杂模板的字体及分页仍需在实际客户端核对。状态与日志不读取密码配置文件。

## 6. 更新、端口冲突与备份

把新生成的完整 `linux-x64/` 上传到单独目录，从原安装目录执行 `sudo bash scripts/manage-linux.sh update --package /新版发布包目录`。数据、密钥、用户和角色保留，显式执行当前 DbUp 增量；服务器保留旧程序及升级前一致备份。不要直接覆盖运行中的应用或只上传一个 DLL。

本脚本使用专用实例，不接管其他 PostgreSQL。新安装发现 5432 已被占用时会停止，可改用专用端口：

```bash
sudo env MONOFLOW_SERVER_NAME=erp.example.com MONOFLOW_PG_PORT=5433 ./scripts/deploy-linux.sh
```

新安装的应用端口读取发布包 `app/appsettings.json` 的 `Urls`（默认 `http://127.0.0.1:5199`）。已有站点升级保持原端口、监听环境变量及 nginx 配置，发布包指定不同端口时停止。数据库端口由 `MONOFLOW_PG_PORT` 控制，已有实例沿用 `<安装根>/config/ports`（旧布局 `/etc/monoflow/ports`）的记录，指定不同端口时停止。既有 .NET 运行时可由 `MONOFLOW_DOTNET` 指定；原生依赖在迁移前检查。

本方案采用独立服务器的 nginx HTTPS 入口。如果与东西说话同机，其 Caddy 可能已占用 80/443、PostgreSQL 16 可能占用 5432；脚本发现冲突会停止，不接管这些服务。同机部署需先安排共同的 HTTPS 入口及独立数据库端口，不能直接替换东西说话的 Caddyfile 或数据库服务。

如果迁移已提交但后续启动失败，脚本保留新旧程序和备份，不擅自启用旧代码。结合部署日志中实际备份路径及 `keys-before-<版本>` 的配置 / 密钥核对恢复；数据库、文件和密钥必须成套。不要把旧程序直接指向已变更的新数据库。

若日志为 `FileNotFoundException` / `Could not load file or assembly`，先核对上传包的 `files.sha256`、对应依赖 DLL、`.deps.json` 与运行目录是否属于同次发布。用完整包更新，不能只补 `MonoFlow.Web.dll`。升级前备份也由旧应用执行，旧程序缺少依赖时需先修复其配套程序文件，再重试更新；重新发布成功不代表服务器已更新。

## 7. 模型与打印

模型随程序放在 `app/models/`，配置使用 `models/ppocrv5-mobile` 和 `models/qwen3-embedding-0.6b-int8/model_int8.onnx`，统一相对于程序目录解析，与 systemd 工作目录无关。绝对路径和已有自定义环境配置仍然有效。无模型的新安装不自动配置 OCR / Embedding；升级包未带模型时，从当前版本复制已有模型。

部署脚本兼容旧包的顶层 `models/` 及旧安装的版本根目录模型。仅当原环境配置仍引用旧版自动生成的绝对路径时，创建指向 `app/models` 的兼容链接，不保留第二份模型。新配置直接使用相对路径。

模型端点不随包复制，不会自动启用付费模型。首次初始化用户兼任系统管理员和业务数据管理员，后者包含初始化时的全部业务权限。自定义角色及已有部署的新增权限须在应用中明确分配，升级不自动扩展已有角色授权。

模板填充输出 Word（.docx）或 Excel（.xlsx）；选择 PDF 时额外生成同一数据的内置版式不可变载体，不是原模板的等版式转换。用于批准的生成合同正文需要 PDF。无需 Office 转换器；原 `Printing__*` 配置不再使用。

## 8. 卸载与重装

**默认卸载服务与程序，保留数据库、附件、密钥、备份和配置。** 请运行实际安装目录中的脚本；新版通过脚本位置识别目录，不能随意复制到 `/tmp` 后当作同一个卸载入口。

新布局以 `/srv/monoflow` 为例：

```bash
# 只读查看：不停止服务、不删除文件
sudo bash /srv/monoflow/scripts/uninstall-linux.sh --check
# 卸载服务和当前程序，保留数据及配置
sudo bash /srv/monoflow/scripts/uninstall-linux.sh --yes
```

### 之前分散部署的目录是否会清理

会识别旧 `/opt/monoflow` 布局。**旧部署仍在使用时**，从它的原入口先检查，再选择执行：

```bash
sudo bash /opt/monoflow/scripts/uninstall-linux.sh --check
sudo bash /opt/monoflow/scripts/uninstall-linux.sh --yes
```

| 内容 | 默认 `--yes` | 加 `--with-data --confirm-data` |
| --- | --- | --- |
| MonoFlow systemd 单元、nginx 站点条目 | 删除，停止对应服务 | 删除 |
| `/opt/monoflow`（旧布局程序、历史版本、脚本和专用运行时） | 删除 | 删除 |
| `/etc/monoflow`（旧布局配置、证书及卸载时保留的生产配置副本） | 保留 | 删除 |
| `/var/lib/monoflow`（旧布局数据库、附件、密钥、备份） | 保留 | 删除 |
| `/var/lib/monoflow-recovery`（恢复任务及可能正在使用的恢复文件） | 保留 | 删除 |
| `/var/www/monoflow-maintenance` | 删除脚本创建的维护页和标记；非空目录保留 | 相同 |
| nginx / PostgreSQL / pgvector 系统软件包、其他站点配置 | 保留 | 保留 |
| MonoFlow 服务账号与群组 | 保留 | 尝试删除 |

新单目录布局的默认卸载只删除 `app/`、`dotnet8/`、`downloads/` 及服务注册内容；保留安装根目录、`config/`、`data/`、`backups/`、脚本与历史程序现场。删除 `app/` 前会把 `app/appsettings.Production.json` 移到 `config/appsettings.Production.json`（root 600），同目录重装时部署脚本自动放回；加删除数据参数才删除配置、数据、恢复目录和两类备份，不会把整个安装根目录递归清空。

确认永久删除旧部署的业务数据时，使用下面这一条，**不要先执行普通卸载再执行它**：普通卸载会把旧 `/opt/monoflow/scripts` 一起删除。

```bash
# 不可恢复的删除：包括旧库、附件、密钥和本机备份；先把完整备份另存到删除范围之外
sudo bash /opt/monoflow/scripts/uninstall-linux.sh --yes --with-data --confirm-data
```

新布局需要删除数据时，把上述脚本路径替换为实际安装目录中的入口。不带 `--yes` 只显示计划；交互删除数据可省略 `--confirm-data`，脚本会要求输入“卸载数据”。目录是软链接时拒绝递归删除。

**切换到新目录后，不要再运行旧卸载脚本。** 新旧安装使用同名 systemd 服务，旧脚本可能影响新服务。应先核对新服务、配置、文件存储和证书的实际引用，验收后只清理指定旧归档。原先上传在 `/var/www/erp.example.com` 的发布包、手工脚本副本和备份不会被自动扫描删除；确认不再引用后再清理重复程序，保留仍需使用的备份。完整迁移顺序见 [LAYOUT.md](LAYOUT.md)。

卸载会删除本项目的 Certbot nginx 重载钩子，但不删除 Certbot 续期定时器、Let's Encrypt 证书或其他站点证书。`/etc/monoflow` 内的自签/自备证书则随删除配置的选项处理；删除前应一并归档。其他站点 nginx 配置保持不变，站点条目缺少本脚本标记、或单元文件内容不含 MonoFlow 时停止。未完成的部署也按已发现的痕迹列出清理计划。

保留数据后的重装：使用单独上传的完整发布包，显式指向原安装目录：

```bash
sudo bash /srv/monoflow-upload/linux-x64/scripts/deploy-linux.sh \
  --package /srv/monoflow-upload/linux-x64 \
  --root /srv/monoflow
```

旧布局的原程序目录若已被卸载，先重新创建 `/opt/monoflow`，再将 `--root` 指向它；保留的 `/etc/monoflow` 会使脚本继续识别旧布局。默认卸载保留在配置目录中的 `appsettings.Production.json` 会在重装时放回应用目录；若已把它删除，重装前需按原连接重建或在部署时提供连接。数据库、账号与密钥保留时，DbUp 跳过已应用的迁移脚本。正常升级一旦进入迁移或新版本启用阶段，后续失败会尝试停服，不自动回切旧程序；仅迁移前失败可重新启动旧版本。

## 9. 恢复与演练

恢复逻辑由独立 C# 进程执行，复用现有 dotnet 与 PostgreSQL 工具，无需 Python。`restore-linux.sh` 只负责加载部署环境并启动 C#。现有 Web 在恢复期间展示维护页并停止业务访问，完成后重启一次并检查；重启时会短暂断连。已有站点升级及恢复均不改 nginx 配置、不重载 nginx，升级也不改变现有应用端口。

原数据库、文件和配置现场保留；成功后同时切换数据库名与 `Storage__Root`。恢复结果、空间要求、失败处置，以及 Windows / 非标准 Linux 的完整可复制命令见 [数据恢复](RECOVERY.md)。手动命令仍支持 `--check`、`--drill`、`--cutover` 和上级备份目录选择。

## 10. 模型花费上限

小易用量受模型、工具目录、上下文和调用轮数影响，按实际请求记录核对。额度按**单个用户**控制，保存在账号上：`users.daily_token_budget` 是该账号**北京时间当日**可用的 prompt+completion tokens（含被中断和失败的轮次，它们已经打到供应商），`0` 表示不限；新建账号按用户类型取默认值（内部 4000 万、客户账号 400 万），之后可在「用户与权限」里逐个调整。新回合、回合内每次模型请求和上下文压缩前均复查额度，超限返回「今天的小易模型额度已用完」。定时任务按任务创建人的额度计，群聊按发消息的人计。管理员可用「重置当日额度」把当天计数清零：`users.quota_reset_at` 记录重置时间，用量窗口从该时刻起算，原始 `model_observations` 一条都不删，审计与工作台用量图照旧。每个账号可在「我的模型用量」（`/xiaoyi/usage`）分页查看自己的请求级明细，时间范围 1/7/30 天，明细只回本人记录。检查依据已入账的用量，不预留尚未返回的并发请求费用；已发出的请求或供应商未返回的 token 用量仍可能导致超额，不是供应商账单的硬上限。生产模型账号应同时配置供应商侧额度。早期的公司级 `MONOFLOW_DAILY_TOKEN_BUDGET` 环境变量已取消，旧 `monoflow.env` 里残留的那一行不再有程序读取。

## 依据与验证边界

安装依据：[Microsoft Linux 运行时](https://learn.microsoft.com/en-us/dotnet/core/install/linux-scripted-manual)、[阿里云 PostgreSQL 18 / EL8 仓库说明](https://help.aliyun.com/zh/ecs/user-guide/build-a-primary-or-secondary-postgresql-architecture)、[PostgreSQL RPM](https://www.postgresql.org/download/linux/redhat/)、[PostgreSQL Ubuntu APT](https://www.postgresql.org/download/linux/ubuntu/)、[pgvector 二进制包](https://github.com/pgvector/pgvector)。RPM 校验仓库与包签名，APT 使用独立 `Signed-By` 密钥校验仓库；不关闭签名检查。

本地检查包括 shell 语法、net8.0 / linux-x64 / win-x64 发布、覆盖更新及文件哈希，以及 `python3 -m unittest discover -s scripts/tests`。脚本测试通过模拟包管理器执行实际安装分支，覆盖三种系统选择、旧安装复用、安装失败、Ubuntu 服务启动策略与集群配置还原。这些 Python 测试不随发布包安装，恢复程序继续复用 dotnet。

尚未连接 ECS，也未在这三种 Linux 实机执行安装。目标主机仍需按 `--check` → 全新安装 → `status` / `diagnose` → 备份恢复演练验收；ACME 签发需在首次安装时选择并核对续期通道。Mac 检查通过不能代替 Linux 实机验收。

## 内测前运行保障

部署、启动和重启应用时，会自动准备手动备份目录，再验证应用进程的挂载环境下 `monoflow` 账号能创建、写入和删除临时文件。检查复用 `install-layout.sh`，依赖部署已安装的 `util-linux`（`nsenter`、`runuser`）。保留 `ProtectSystem=strict`，不自动扩大可写范围。

例如安装在 `/var/www/erp.example.com`，更新安装目录下的 `deploy-linux.sh`、`manage-linux.sh` 和 `install-layout.sh` 后执行：

```bash
sudo /var/www/erp.example.com/scripts/manage-linux.sh restart app
```

该命令先准备目录、执行 `daemon-reload`，再重启应用并检查健康与备份写入。会短暂中断应用访问，不重启数据库、不执行恢复或迁移。成功会显示“备份目录可写”和“应用运行正常”；宿主机准备失败时不执行重启；重启后的验证失败会返回非零退出码并说明只读文件系统、权限不足或其他错误，不循环重启。只执行 `start` 时，已运行的应用不会被强制重启；如提示挂载环境不可写，改用上述 `restart app`。

目录读取当前 `config/monoflow.env` 的 `Backup__Directory`（旧布局为 `/etc/monoflow/monoflow.env`），不作为 shell 脚本执行。支持普通或单/双引号包裹的单行绝对路径，不支持空格、特殊字符和路径跳转。默认目录及其子目录自动创建并设置为 `monoflow` 所有、权限 `700`，不递归修改已有备份。自定义外部目录或符号链接目标只检查可写性，由管理员提前准备，不自动修改权限。若更换目录，仍须同步服务 `ReadWritePaths`；脚本不会把“宿主机可以写”当作“应用可以写”。同时核对运行进程中的备份目录配置，避免把尚未生效的新配置误报为成功。此检查仅验证文件写入，不代替完整备份与恢复验证。

`/health/live` 只表示进程存活；部署、启动和重启使用 `/health/ready`，核对数据库可连接、当前迁移齐全、文件目录可读写，失败返回 503。端点不返回连接字符串或文件路径。就绪检查不代替后台任务巡检、模型实测或多人压力验证。

新版部署安装 `monoflow-backup.timer`，每天北京时间 03:00 后随机延迟至多 10 分钟备份，补执行错过的计划。复用应用 `--backup` 的一致性快照与文件哈希校验，同时保存 Cookie / 模型密钥、`monoflow.env` 及存在时的 `app/appsettings.Production.json`。完整定时包保存在安装目录的 `backups/scheduled/`（旧布局为 `/var/lib/monoflow/scheduled-backups`），仅 root 可访问；默认保留 14 天，只在本次成功后清理带完成标记的旧定时包，不清理手动备份、失败包或恢复演练目录。

“备份与恢复”页面分为定时完整备份和手动备份。定时区通过现有服务器控制 socket 的只读入口查询实际 systemd 状态、计划、下次执行、最近任务结果和最多 8 个本地完整包；仅有 `system.backup` 权限的内部用户可查询。不会向应用开放密钥、环境文件或任意系统命令。完成标记表示本地包生成完成，镜像仍可能失败，需同时查看最近任务结果；超过 26 小时未更新会提示检查。手动区只统计页面创建的数据库与文件备份，不再用手动备份时间判断定时任务健康。旧控制器或非 Linux 环境显示状态不可用，手动功能继续保留；此功能需一并更新服务器应用及其控制入口。

定时和手动备份现在共用下方管理列表，并标明来源，可按来源筛选。定时记录直接扫描受保护的归档目录，已有完整包无需补写数据库，数据库恢复后仍能看到；列表显示最近 100 条。定时包的详情和恢复提交均经现有 root 控制服务，Web 不读取密钥或配置正文。页面不提供备份清理、勾选或批量删除入口，需要手动清理时由运维人员在服务器上处理。定时任务仍按保留天数自动清理过期完整包，并避让排队中的恢复；镜像不随本地留存清理删除。页面恢复沿用独立任务、快照及完整性验证，不自动替换部署配置或密钥；换机恢复仍由管理员按说明执行。升级需同时更新应用、控制入口和 `backup-linux.sh`；不需要数据库迁移。

查看定时备份详情或提交恢复提示目录访问失败时，不能据此判断为备份正在运行。旧控制单元在 `ProtectSystem=strict` 下只放行恢复目录，会阻止备份锁文件写入。新版 `monoflow-recovery@.service` 仅增加定时归档目录和 `/run/lock/monoflow-backup.lock` 的写入范围，Web 权限不变；`/etc/tmpfiles.d/monoflow-backup.conf` 在部署和开机时准备锁文件，保留已存在的锁文件，不替换正在使用的锁。安装时也会创建 root 专用归档目录。升级须使用完整部署流程，单换 DLL 或重启应用不会修正旧 systemd 单元。

可只读核对控制单元与近期日志：

```bash
sudo systemctl cat monoflow-recovery@.service
sudo journalctl -u 'monoflow-recovery@*' -n 80 --no-pager
```

新版会分别提示备份锁忙、其他控制操作忙、目录访问失败及控制服务不兼容。通信中断后应刷新核对实际任务结果，不能将“未确认”当作操作未发生。日志仅记录错误类别与系统错误码，不输出请求正文、密钥或配置内容。

在 `<安装根>/config/monoflow.env`（旧布局 `/etc/monoflow/monoflow.env`）可设置 `Backup__RetentionDays=30`；配置 `Backup__MirrorDirectory=/mnt/backup/monoflow` 后才复制异地副本，另设 `Backup__MirrorMount=/mnt/backup` 指定预期挂载点；镜像目录本身就是挂载点时可省略后者。目录须提前创建且可写，挂载必须与业务数据使用不同文件系统。开始备份、复制前和复制后均检查挂载；缺失、落入本机文件系统或不属于指定挂载时失败，保留已有备份且不执行过期清理。复制使用已进入的目标目录，避免掉挂载后切换到下面的本机目录。不同文件系统不等于已确认异地容灾，存储来源仍需部署时核验。未配置镜像时仅有本机备份，不具备整机故障恢复保障。镜像端保留策略由该存储管理，本机任务不删除镜像副本。环境文件由 systemd 读取，不要作为 shell 脚本执行。

```bash
sudo systemctl start monoflow-backup.service
sudo systemctl status monoflow-backup.timer monoflow-backup.service
sudo journalctl -u monoflow-backup -n 80 --no-pager
```

备份失败会留下 systemd 失败状态并写入错误日志；上线环境需把服务失败、备份超时未成功、磁盘空间和后台任务持续失败接入现有监控。未配置接收方前不会发送外部通知。

如需单独验收恢复能力，可用 `--verify-restore` 到隔离数据库，核对附件、登录和单据；它会停用模型配置，不能直接当作正式恢复结果。正式恢复应使用本节服务器入口或 `--restore-recovery`，并配套原密钥核对模型凭据解密。运行配置与密钥包包含敏感信息，禁止放入发布包。

未保存表单仍是当前连接内的临时草稿。内测部署安排维护窗口，通知使用者先保存；服务重启不承诺恢复未保存输入。发布前执行全量测试、真实 Linux 目标发布及包哈希检查；目标服务器仍需完成 HTTPS、上传下载、PDF、OCR、后台任务和多人使用验收。

### 页面提交正式恢复

完整发布包安装仅应用账号组可访问的 Unix Socket。管理员核对备份时间并输入确认文字后提交；C# 任务独立执行，任务状态保存在数据库之外。没有任务时恢复服务为 inactive 属正常状态。Windows 保留手动入口，macOS 开发环境不提供正式恢复按钮。

恢复中的原 Web 和重启后的 Web 都先检查维护状态。请求、小易和后台任务停止后才开始切换；失败不开放业务。详细命令与限制见 [数据恢复](RECOVERY.md)。
