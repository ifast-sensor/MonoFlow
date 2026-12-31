#!/usr/bin/env bash
# Read-only incident report; no service restart, configuration reads, or business writes.
set -euo pipefail
conversation="${1:-}"
database="${2:-monoflow}"
if [[ ! "$conversation" =~ ^[[:xdigit:]]{8}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{4}-[[:xdigit:]]{12}$ ]]; then
  printf '用法：sudo bash diagnose-agent-history.sh 会话UUID [数据库名，默认monoflow]\n' >&2
  exit 2
fi
[[ "$database" =~ ^[A-Za-z0-9_]+$ ]] || { printf '数据库名无效。\n' >&2; exit 2; }
[[ $EUID = 0 ]] || { printf '请通过 sudo 运行，以读取服务进程与本机 PostgreSQL socket。\n' >&2; exit 2; }
umask 077
report=$(mktemp /tmp/monoflow-agent-history.XXXXXXXX.txt)
exec 3>&1
exec > "$report" 2>&1
trap 'printf "诊断报告：%s\n" "$report" >&3' EXIT
printf '=== 服务状态（只读） ===\n'
date -u '+%Y-%m-%d %H:%M:%S UTC'
systemctl show monoflow.service -p ActiveState -p SubState -p MainPID -p ActiveEnterTimestamp || true
printf '\n=== 会话关联日志（最近两小时；可能未记录历史校验原因） ===\n'
journalctl -u monoflow.service --since '2 hours ago' --no-pager -o short-iso 2>/dev/null |
  grep -F "$conversation" | tail -n 100 || true

printf '\n=== 会话与权限元数据 ===\n'
pg_pid=$(systemctl show monoflow-postgresql.service -p MainPID --value)
[[ "$pg_pid" =~ ^[1-9][0-9]*$ && -d "/proc/$pg_pid" ]] || {
  printf '未找到专用本机 PostgreSQL 服务。报告已保留；外置数据库需使用现有数据库客户端查询。\n'; exit 1;
}
pg_data=$(readlink -f "/proc/$pg_pid/cwd")
pg_exe=$(readlink -f "/proc/$pg_pid/exe")
pg_user=$(systemctl show monoflow-postgresql.service -p User --value)
[[ -n "$pg_user" && "$pg_user" != root && -r "$pg_data/postmaster.pid" ]] || {
  printf '无法安全确定数据库服务账号或目录，未尝试其他账号。\n'; exit 1;
}
pg_port=$(sed -n '4p' "$pg_data/postmaster.pid")
pg_socket=$(sed -n '5p' "$pg_data/postmaster.pid")
pg_psql="$(dirname "$pg_exe")/psql"
[[ -x "$pg_psql" && "$pg_port" =~ ^[0-9]+$ && "$pg_socket" = /* && -S "$pg_socket/.s.PGSQL.$pg_port" ]] || {
  printf '未找到可用本机 psql/socket，未读取或输出连接密码。\n'; exit 1;
}
runuser -u "$pg_user" -- env PGCONNECT_TIMEOUT=5 PGOPTIONS='-c default_transaction_read_only=on' \
  "$pg_psql" -X -w -P pager=off -v ON_ERROR_STOP=1 -v conversation="$conversation" \
  -h "$pg_socket" -p "$pg_port" -d "$database" <<'SQL'
BEGIN READ ONLY;
SET LOCAL statement_timeout='15s';
SET LOCAL TIME ZONE 'Asia/Shanghai';
\echo '--- 会话信息 ---'
SELECT id,company_id,kind,owner_id,context_revision
FROM agent_conversations WHERE id=:'conversation'::uuid;
\echo '--- 最近3轮：原始错误及引用信息（不含正文） ---'
SELECT id,created_at,state,error,author_id,executor_user_id,continuation_proposal_id,
       char_length(answer) AS answer_characters,guard_json::jsonb AS source_guard
FROM agent_turns WHERE conversation_id=:'conversation'::uuid AND invoke_agent AND deleted_at IS NULL
ORDER BY created_at DESC,id DESC LIMIT 3;
\echo '--- 最近提案结果（不含参数正文） ---'
SELECT id,turn_id,kind,operation,state,result_id,result_number,requested_by,executor_user_id,
       confirmation_source,created_at
FROM agent_proposals WHERE conversation_id=:'conversation'::uuid
ORDER BY created_at DESC,id DESC LIMIT 6;
\echo '--- 最近回合相关账号的实际角色授权 ---'
WITH recent AS (
 SELECT author_id,executor_user_id FROM agent_turns
 WHERE conversation_id=:'conversation'::uuid AND invoke_agent AND deleted_at IS NULL
 ORDER BY created_at DESC,id DESC LIMIT 3
), actors AS (SELECT author_id AS id FROM recent UNION SELECT executor_user_id FROM recent)
SELECT u.id,u.name,u.active,g.permission,g.scope
FROM actors a JOIN users u ON u.id=a.id
LEFT JOIN user_roles ur ON ur.company_id=u.company_id AND ur.user_id=u.id
LEFT JOIN role_grants g ON g.company_id=ur.company_id AND g.role_id=ur.role_id
ORDER BY u.id,g.permission,g.scope;
ROLLBACK;
SQL
printf '\n诊断完成。仅查询，未修改业务数据、权限或服务配置。\n'
