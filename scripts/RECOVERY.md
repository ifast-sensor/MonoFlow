> Linux 新部署直接使用发布包所在目录；配置在 `config/`，数据在 `data/`，备份在 `backups/`。目录说明、升级及旧部署迁移/清理见 [LAYOUT.md](LAYOUT.md)。本文中的 `/opt/monoflow` 为旧布局示例，新部署请替换为实际安装目录。

# 数据恢复

恢复入口共用 C# 实现和现有 dotnet 运行时，仍需 PostgreSQL 的 `pg_restore`。不需要 Python，不增加网关，不修改或重载现有 nginx。

| 环境 | 入口 | 行为 |
| --- | --- | --- |
| 标准 Linux 部署 | 备份详情 → 确认恢复 | 独立系统任务恢复，Web 展示维护页，成功后重启并检查 |
| 标准 Linux 部署，页面不可用 | `restore-linux.sh` | 同一套 C# 恢复流程；原业务库可损坏或缺失 |
| Windows / 非标准 Linux | `restore-windows.ps1` / `restore-manual.sh` | 生成新库与新文件目录，管理员手动切换 |
| macOS 开发环境 | 无正式恢复入口 | 在目标部署服务器操作 |

备份包必须含 `manifest.json`、`database.dump` 和 `files/`。归档不是可直接执行的 SQL。恢复程序核对文件哈希、数据库基线和实际业务账号的访问能力，不自动迁移旧版本备份。

## Linux 页面恢复与命令

完整部署包会配置 `monoflow-recovery.socket` 和按需执行的 C# 系统任务。Web 不持有恢复管理员权限，也不需要 sudo。备份目录使用当前 `Backup__Directory`，恢复执行不依赖网页连接。

流程：校验私有备份快照 → Web 拒绝新业务并结束现有操作、小易与后台任务 → 释放数据库连接 → 恢复新库和文件 → 以实际业务账号验证 → 同时切换数据库名与文件目录 → 重启 Web → 就绪后开放访问。

恢复主体期间由原 Web 返回维护页。最后重启 Web 会短暂断连；nginx 当时显示什么取决于原有配置。失败保留维护。Web 意外重启时会先读取恢复状态，即使业务数据库不可用，也能启动只提供维护页的入口。

在部署服务器执行下列命令。备份路径通过输入获取，不把示例目录当作真实目录：

```bash
read -r -p '完整备份目录或其上级目录：' recovery_bundle
sudo /opt/monoflow/scripts/restore-linux.sh --check --bundle "$recovery_bundle"
sudo /opt/monoflow/scripts/restore-linux.sh --drill --bundle "$recovery_bundle"
sudo /opt/monoflow/scripts/restore-linux.sh --cutover --bundle "$recovery_bundle" --yes
unset recovery_bundle
```

`--check` 只校验。`--drill` 不切换应用，成功后默认删除演练产物，加 `--keep` 可保留。`--cutover` 不带 `--yes` 只显示计划；执行时需输入“覆盖线上数据”，非交互环境必须加 `--confirm`。指定上级目录时按包名选择最新完整包，执行前打印所选路径；选择某一历史备份时应指定完整包目录。

每次切换都保留原库和原文件，`--preserve-damaged` 作为旧命令兼容选项保留。页面恢复沿用当前配置与密钥。管理员需要恢复密钥或其他环境设置时，可显式使用 `--with-keys` / `--with-config`，要求备份额外含 `keys/`、`monoflow.env`、`keys.sha256`；仍保留当前运行身份、密钥位置和 HTTP 监听配置，拒绝改变监听地址的配置包。

状态、配置现场和恢复文件位于 `<安装根>/data/recovery`，旧布局为 `/var/lib/monoflow-recovery`。成功后 `Storage__Root` 指向其中已验证的新目录；原数据库和原文件保留。**不要按临时文件清理这个目录**，当前应用可能正在使用其中的文件。手动备份的“清理记录”不删除服务器备份包；定时备份清理会删除所选本地包。两者均不清理这些恢复现场。

容量估算合并同一文件系统的新增需求，并保留至少 2 GiB 或总容量 10%（取较大者）。复制时也检查余量。自定义表空间、外置 WAL、非标准 PostgreSQL 身份使用手动入口。空间检查不是磁盘预留，仍可能因其他进程写入而失败。

## 失败后处理

```bash
sudo journalctl -u monoflow-recovery.service -n 150 --no-pager
sudo journalctl -u monoflow.service -n 100 --no-pager
```

保持维护，先核对当前配置、任务记录与恢复结果。失败任务不自动重试。数据库和文件必须成对切换，恢复前环境文件在对应任务的 `.work/monoflow.env.before`，切换记录在 `.work/switch.json`。使用 `--with-keys` 时还保留密钥现场。原库、原文件和失败产物不能当作已验证备份包。

管理员修复或回退配置后，用下面的命令重启当前配置并检查；只有检查通过才解除维护，原失败任务记录仍保留。不要直接删除维护状态文件：

```bash
sudo /opt/monoflow/scripts/restore-linux.sh --resume --yes --confirm
```

也可重新执行已确认的 `--cutover`。如果 PostgreSQL 集群或磁盘本身不能运行，先修复运行环境。

## Windows 手动恢复

使用 Windows 发布包、匹配的 dotnet 运行时、PostgreSQL 工具和 PowerShell 7。管理员与业务连接须指向同一实例、使用不同身份；业务账号不能是超级用户。管理员连接只用于恢复进程。

```powershell
$recoveryApp = Read-Host '程序目录（含 MonoFlow.Web.dll）'
$recoveryBundle = Read-Host '完整备份目录'
$recoveryScript = Read-Host 'restore-windows.ps1 完整路径'
pwsh -File $recoveryScript -AppDirectory $recoveryApp -Bundle $recoveryBundle
try {
  $env:Recovery__AdminConnection = [System.Net.NetworkCredential]::new('', (Read-Host '管理员连接串' -AsSecureString)).Password
  $env:ConnectionStrings__MonoFlow = [System.Net.NetworkCredential]::new('', (Read-Host '业务连接串（同一 PostgreSQL 实例）' -AsSecureString)).Password
  $recoveryOutput = Read-Host '受保护的绝对输出目录'
  & $recoveryScript -AppDirectory $recoveryApp -Bundle $recoveryBundle -OutputDirectory $recoveryOutput -Execute
} finally {
  Remove-Item Env:Recovery__AdminConnection, Env:ConnectionStrings__MonoFlow -ErrorAction SilentlyContinue
}
```

## 非标准 Linux 手动恢复

```bash
(
  set -e
  read -r -p '程序目录（含 MonoFlow.Web.dll）：' recovery_app
  read -r -p '完整备份目录：' recovery_bundle
  read -r -p 'restore-manual.sh 完整路径：' recovery_script
  bash "$recovery_script" "$recovery_app" "$recovery_bundle"
  read -r -s -p '管理员连接串：' Recovery__AdminConnection; printf '\n'
  read -r -s -p '业务连接串（同一 PostgreSQL 实例）：' ConnectionStrings__MonoFlow; printf '\n'
  read -r -p '受保护的绝对输出目录：' recovery_output
  export Recovery__AdminConnection ConnectionStrings__MonoFlow
  bash "$recovery_script" "$recovery_app" "$recovery_bundle" "$recovery_output" --execute
)
```

手动入口仅创建新数据，不停启服务、不替换旧库或原配置。成功输出的 `restore-result.json` 必须是 `ready_for_manual_switch`；存在 `recovery-incomplete.json` 或状态为 `prepared` 时不要切换。确认结果后停止全部业务实例，同时修改数据库名和 `Storage__Root`，授予业务身份文件访问权限，保留匹配的配置及密钥，再启动并核对 `/health/ready`、单据、附件和模型凭据。维护展示按实际托管方式安排，脚本不修改 nginx。

输出目录不能位于备份包内，不能含软链接或 Windows 目录联接。网页备份不含密钥与服务器配置；换机恢复必须另外准备它们。当前库、备份和新库会同时占用空间。
