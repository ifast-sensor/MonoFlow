# 安装目录与旧部署清理

## 新安装

将完整 Linux 发布包放到最终安装目录（例如 `/srv/monoflow` 或 `/var/www/erp.example.com/monoflow`），在该目录执行：

```bash
sudo bash scripts/deploy-linux.sh
```

程序直接运行在此目录，不再另复制到 `/opt/monoflow/releases`。

| 位置 | 内容 | 升级时 |
|---|---|---|
| `app/` | 应用程序、静态资源、随包模型、服务器生产配置 `appsettings.Production.json` | 替换程序文件；部署脚本把生产配置复制到新版本，旧程序保留在 `.previous-时间/` |
| `config/` | monoflow.env、运行时位置、端口、域名、证书配置与安装记录 | 保留 |
| `data/` | PostgreSQL 数据、附件/资料、密钥、恢复任务及其文件现场 | 保留 |
| `backups/manual/` | 页面生成的数据库与登记文件备份 | 保留 |
| `backups/scheduled/` | 定时完整备份，另含密钥与环境配置 | 按备份保留策略管理 |
| `scripts/` | 部署、管理、备份、恢复入口 | 随新包更新 |
| `dotnet8/`、`postgresql-18` | 必要时安装的专用运行时、指向系统 PostgreSQL 程序的链接 | 复用 |

服务日志优先从系统 journal 查看：`sudo bash scripts/manage-linux.sh logs`。应用 NLog 还配置了 `app/Logs/` 文件输出，但标准 systemd 的应用目录写入受限，不应依赖该文件目录判断服务是否有日志。systemd 注册文件、nginx 站点条目和 Certbot 系统证书按系统规范管理。

安装根目录使用 root 所有、monoflow 组可遍历；`config/` 默认为 root 700；`app/appsettings.Production.json` 为 root:monoflow 640，与 `appsettings.json` 同目录；环境文件仍为 root 600。不要把安装目录设为静态网站根目录，也不要给 nginx/公网账号开放这些目录。nginx 只反向代理应用。

安装根绝对路径不超过 70 字符，目录名称仅支持英文字母、数字、`-_.` 和 `/`；不要放在 `/root` 或 `/home`（服务启用了 ProtectHome）。每台服务器仍只允许一套标准 MonoFlow 服务。

## 更新与恢复

### 将现有连接配置迁到 JSON

先部署包含此修复入口的新版程序，然后在**已安装目录**执行：

```bash
sudo bash scripts/repair-production-json.sh --check
sudo bash scripts/repair-production-json.sh --apply
sudo bash scripts/manage-linux.sh restart app
```

脚本在服务器本机按顺序查找连接：当前 `app/`、`config/` 的生产配置，`monoflow.env`，运行中的应用进程，安装目录与执行目录里的旧程序副本，配置迁移/升级/定时备份、恢复现场，以及 Linux 标准目录（`/etc/monoflow`、`/var/lib/monoflow`、`/opt/monoflow`）；不需要手填，也不输出密码。仅迁移数据库连接，其他环境项保留。公共 `app/appsettings.json` 随包更新，服务器私有设置放在同一目录的 `app/appsettings.Production.json`（旧布局为 `/opt/monoflow/current/app/appsettings.Production.json`），权限 root:monoflow 640。该文件不进入发布包；新安装由 `deploy-linux.sh` 直接生成，升级时部署脚本在切换程序目录前把它复制到新版本，只有已有安装需要手动执行上面的迁移命令。旧版本程序目录可能保留当时的副本，清理旧目录时一并处理。

默认只检查；`--apply` 先在 `config/before-production-json-*` 保存原文件，再写入 JSON 并移除环境文件中的连接项。已有 JSON 的其他设置保留；两处连接不同时停止，确认以环境文件为准才加 `--from-env`。不支持跨行环境赋值，遇到它会停止并保留原文件。所有来源都不可用时，仅当本机 PostgreSQL socket 可用、集群中恰好只有一个 `monoflow` 业务库（避免猜中恢复前的旧库）且 `monoflow` 账号能登录，才重建标准连接；只执行 `SELECT 1` 验证，不修改数据库。否则停止并列出已检查位置。当前安装的程序还没升级到读取 app 生产配置的版本时，加 `--keep-env`：JSON 照常写入，环境文件暂时保留同一连接，旧程序仍可启动和升级；部署新版后再执行一次不带 `--keep-env` 的 `--apply` 清除环境连接。脚本不重启服务；迁移后按上面的命令重启验证运行状态。旧版程序不支持该入口，不能只复制脚本而不更新程序。

配置优先级为：应用 JSON → 服务器 JSON → 环境变量 → 命令行。环境变量覆盖仍保留，供恢复进程临时指定连接。恢复继续通过一次原子替换环境文件同步切换数据库与附件目录，当前 `app/appsettings.Production.json` 保留；`--with-config` 恢复环境文件，不覆盖该 JSON。恢复后若要把新连接收回 JSON，执行 `repair-production-json.sh --apply --from-env`。完整定时备份包含 JSON 及校验值，供人工恢复配置；迁移前的旧备份仍兼容。

默认卸载保留数据时，卸载脚本会把 `app/appsettings.Production.json` 移到配置目录的 `appsettings.Production.json`（新布局 `config/`，旧布局 `/etc/monoflow`，root 600）；在同一个安装目录重装时，部署脚本自动放回 `app/` 并恢复 640 权限。`--with-data` 会连同配置一起删除。

### 更新程序

新版发布包上传到一个单独目录，**不要覆盖正在运行的 app**。从原安装目录执行：

```bash
sudo bash scripts/manage-linux.sh update --package /srv/monoflow-upload/linux-x64
```

脚本先检查发布包，停应用并用原程序备份，再迁移数据库、替换 app、启动并检查应用及 HTTPS。数据库迁移后失败不会自动降级程序；旧程序、备份和失败现场保留。检查通过后，新包上传目录可以删除；`.previous-时间` 为旧程序副本，确认当前版本稳定且不再需要排查/回退时再清理。`.upgrade-时间` 只有在部署成功且不含 app 子目录时才是可删除的暂存元数据。

也支持手动停应用、备份后覆盖完整 `app/`，再执行 `manage-linux.sh start`；程序会在启动时自动补齐 DbUp 迁移。保留服务器配置、数据、附件、密钥和备份。手动覆盖不会执行部署脚本的自动备份及安装配置更新；涉及运行时或服务配置变化时使用上述 `update` 流程。

恢复页面显示当前服务器的完整命令，也可在安装目录执行：

```bash
sudo bash scripts/restore-linux.sh --check --bundle /完整备份目录
sudo bash scripts/restore-linux.sh --cutover --bundle /完整备份目录 --yes
```

第二条会要求输入“覆盖线上数据”。无需手填连接串或应用路径，恢复后检查并重启应用。Windows 仍使用 PowerShell 手动恢复及人工停启，见 RECOVERY.md。

## 已有 /opt 部署怎么办

**新版不会静默迁移或删除旧安装。** 旧部署从原入口更新可继续使用原位置，证书与数据配置保持原样：

```bash
sudo bash /新版发布包目录/scripts/deploy-linux.sh --package /新版发布包目录 --root /opt/monoflow
```

在没有迁移前，以下均不能当作垃圾删除：

- `/opt/monoflow`：正在运行的程序、脚本和可能使用的 .NET 运行时。
- `/etc/monoflow`：正在使用的配置及可能存放的证书。
- `/var/lib/monoflow`：数据库、文件、密钥与备份。
- `/var/lib/monoflow-recovery`：恢复记录，以及**恢复后可能正在使用的文件目录**。
- `/var/www/monoflow-maintenance`：旧 nginx 配置可能仍引用的维护页。

先核对实际引用（不打印连接串与密码）：

```bash
sudo systemctl show monoflow monoflow-postgresql --property=WorkingDirectory --property=ExecStart --property=EnvironmentFiles
sudo bash /opt/monoflow/scripts/manage-linux.sh diagnose
sudo sed -n '/^Storage__Root=/p; /^Security__CookieKeyRing=/p; /^Security__ModelKeyRing=/p; /^Backup__Directory=/p' /etc/monoflow/monoflow.env
```

**仅想清理重复上传内容**：检查以上输出及 nginx 引用，确认上传目录不承担应用、文件、备份或证书用途后，只清理其中重复的 `app`、`scripts`、发布元数据。用户上传的 backups 必须另行保留。不要对整个 `/var/www/erp.example.com` 执行递归删除。

## 迁到单目录（安排一次维护窗口）

推荐新主机部署、恢复完整备份、验收后切域名，旧机留作回退。同机迁移需要重建标准数据库实例，不是简单移动 app：

1. 暂停业务写入、停止定时备份；执行旧安装完整备份服务，并把完成的备份包复制到安装目录以外的受保护位置。执行 `restore-linux.sh --check --bundle 完整备份目录` 校验。该包必须包含 `database.dump`、`files/`、`manifest.json`、`keys/`、`monoflow.env`、`keys.sha256`。仅页面备份不足以迁移加密密钥。
2. 保存上述引用信息、现有 nginx 站点配置和 systemd 单元。另行归档旧配置、数据、证书、程序和恢复目录。数据库物理目录的归档须在停应用、备份/恢复任务和 PostgreSQL 服务后执行；不要把运行中的物理目录复制当作可恢复备份。
3. 用**旧安装的**卸载脚本先 `--check`，再 `--yes`；不要使用 `--with-data`。它会移除旧服务/站点和旧程序，但保留数据与配置。须先完成第 2 步，特别是程序和证书归档。
4. 将保留的旧数据、配置与恢复目录移到一个 root 专用的归档位置，不删除。这样 `/etc/monoflow` 不再被识别为活动旧部署。新的部署脚本会拒绝在旧配置仍存在时另建一套库。
5. 在最终新目录安装完整包。沿用原域名、端口和证书方式；自备/自签证书从归档复制到新 config/tls 后通过 `MONOFLOW_TLS_CERT`、`MONOFLOW_TLS_KEY` 指向它们；ACME 证书与续期继续按现有证书逻辑复用。不要直接复制旧 monoflow.env 覆盖新配置（里面有旧数据库 socket、存储和运行时路径）。
6. 用新安装的 `restore-linux.sh --cutover --bundle 完整备份目录 --yes --with-keys` 恢复数据库、登记文件和密钥；保持新部署配置。核对旧环境中自行增加的业务配置，按需补入新 config/monoflow.env，保留新路径和连接设置。
7. 检查登录、附件下载、模型密钥解密、数据库记录、HTTPS 和一次新备份，再开放访问。保留旧归档与独立备份一段验收期。确认新服务、配置、nginx 和证书均不再引用旧位置，才删除指定旧归档。

**切换后不能再运行旧卸载脚本**：服务名称相同，它可能卸载新服务。不要删除系统 PostgreSQL/nginx 包、服务账号或 Certbot 证书来清理旧目录。迁移失败保留新旧现场，依据已保存的配置和数据回退；本脚本不会自动迁移或替你删除生产数据。
