# MonoFlow 1.0 数据库基线

[20261231_000_initial.sql](../../../src/MonoFlow.Infrastructure/Migrations/20261231_000_initial.sql) 是 1.0 唯一的新库初始化脚本。由应用的 DbUp 执行，安装脚本只负责准备数据库、所有者和 vector 扩展。请使用 `--migrate`，直接把 SQL 导入业务库会缺少 DbUp 记录。

| 数据库状态 | 处理方式 |
| --- | --- |
| 空库 | 创建最终结构，写入 109 项内置权限并初始化读取版本计数器。DbUp 只登记一条基线。首次管理员另用 `--bootstrap` 创建。 |
| 以 20261022 为基线的旧库 | 按原名称识别迁移，从 [archive](archive) 补齐尚未执行的 67 项增量中的缺项。保留已执行记录及时间，不重放建表脚本。 |
| 已完成 1.0 初始化或旧版全部迁移 | 只应用日后新增的迁移。两条路径共用新的增量脚本。 |
| 非空且无受支持基线，存在未知、混合或重复记录 | 停止升级，先核实原部署版本与数据。不要自行改写日志。 |

旧版初始脚本只供测试还原历史起点。后续修改请在当前 Migrations 目录增加日期更晚的脚本，并更新测试，保持已发布脚本不变。升级前备份数据库、登记文件和密钥，按[部署说明](../../README.md)操作。

## 复核生成过程

仅用于维护者复查。使用 PostgreSQL 18、pgvector 和独立空库，先以整理前的应用运行 `--migrate`。通过 PGHOST、PGUSER 和 PGDATABASE 指定这个临时库，在仓库根目录运行下列命令。生成器会从同一个库核对权限目录。

```bash
pg_dump --schema-only --no-owner --no-privileges --no-comments --no-tablespaces \
  -T public.schemaversions -T public.schemaversions_schemaversionsid_seq > raw.sql
python3.12 deploy/baseline/generate_baseline.py raw.sql src/MonoFlow.Domain/Security/Access.cs candidate.sql
```

1.0 初始结构共 145 张表、8 个视图、18 个函数，不含 DbUp 日志表。读取版本触发器由数据库函数统一创建。生成时只保留结构、内置权限和固定的计数器初值，不导出业务行。

在第二个空库执行新应用的 `--migrate` 和 `--check-schema`，重复一次。用相同参数导出结构，排除 pg_dump 的随机 restrict 标记后逐字比较，再按 code 排序比对权限。恢复检查仅验证迁移记录，不能代替实际结构比对。
