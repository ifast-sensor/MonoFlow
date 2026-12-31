#!/usr/bin/env python3.12
"""Turn a pg_dump --schema-only dump into the embedded MonoFlow baseline.

The baseline is a final structure, not a replay of history: pg_dump noise is stripped,
identity columns are folded back into CREATE TABLE, and only the built-in permission rows
are appended. Use a disposable database initialized by the previous application.
"""
import re
import subprocess
import sys

PREAMBLE_END = "SET row_security = off;"
COMMENT_BLOCK = re.compile(r"^--\n-- Name: .*; Type: .*; Schema: .*; Owner: -\n--\n\n?", re.M)
IDENTITY = re.compile(
    r"ALTER TABLE (?:ONLY )?public\.(?P<table>\w+) ALTER COLUMN (?P<column>\w+) ADD "
    r"GENERATED (?P<mode>ALWAYS|BY DEFAULT) AS IDENTITY \(\n(?P<body>.*?)\n\);\n\n?",
    re.S,
)
CONSTRAINT = re.compile(
    r"ALTER TABLE ONLY public\.(?P<table>\w+)\n    ADD CONSTRAINT (?P<name>\w+) (?P<definition>[^;]*?);\n\n?", re.S
)
JOURNAL = re.compile(
    r"^(CREATE SEQUENCE public\.schemaversions_\S+\n(?: {4}\S.*\n)+? {4}CACHE \d+;\n\n?"
    r"|ALTER SEQUENCE public\.schemaversions_\S+.*?;\n\n?"
    r"|ALTER TABLE ONLY public\.schemaversions ALTER COLUMN .*?;\n\n?)",
    re.M | re.S,
)


def table_block(text: str, table: str) -> tuple[int, int]:
    start = text.index(f"CREATE TABLE public.{table} (")
    return start, text.index("\n);", start) + len("\n);")


def inline_constraints(text: str) -> str:
    # pg_dump defers every primary key, unique key and foreign key. Fold the ones the table order
    # already allows back into CREATE TABLE so the baseline reads as a final structure; only forward
    # or cyclic references remain as trailing ALTER statements.
    while True:
        candidate = None
        for item in CONSTRAINT.finditer(text):
            definition = " ".join(item.group("definition").split())
            _, end = table_block(text, item.group("table"))
            ref = re.match(r"FOREIGN KEY .* REFERENCES public\.(\w+)", definition, re.S)
            if ref and ref.group(1) != item.group("table"):
                position = text.find(f"CREATE TABLE public.{ref.group(1)} (")
                if position == -1 or position > end:
                    continue
            candidate = (item.start(), item.end(), item.group("name"), definition, end)
            break
        if candidate is None:
            return text
        statement_start, statement_end, name, definition, block_end = candidate
        insertion = ",\n    CONSTRAINT " + name + " " + definition
        text = text[: block_end - 3] + insertion + text[block_end - 3 :]
        offset = len(insertion)
        text = text[: statement_start + offset] + text[statement_end + offset :]


def clean(text: str) -> str:
    text = re.sub(r"^\\(restrict|unrestrict) \S+\n", "", text, flags=re.M)
    head, _, tail = text.partition(PREAMBLE_END)
    if not tail:
        raise SystemExit("pg_dump preamble marker missing; check the dump flags")
    text = tail
    text = text.replace("CREATE SCHEMA public;\n", "")
    text = COMMENT_BLOCK.sub("", text)
    text = JOURNAL.sub("", text)

    identities = list(IDENTITY.finditer(text))
    text = IDENTITY.sub("", text)
    for item in identities:
        table, column, mode, body = item.group("table", "column", "mode", "body")
        define = re.compile(
            rf"^(?P<indent>[ ]+) (?P<name>{column}) (?P<type>[\w ]+?)(?P<not> NOT NULL)?,$", re.M)
        block = re.search(rf"CREATE TABLE public\.{table} \(\n.*?^\);", text, re.S | re.M)
        if block is None:
            raise SystemExit(f"CREATE TABLE for {table} missing while folding identity")
        match = define.search(text, block.start(), block.end())
        if match is None or match.group("name") != column:
            raise SystemExit(f"identity column {table}.{column} not found in CREATE TABLE")
        folded = f"{match.group('indent')} {column} {match.group('type').strip()} GENERATED {mode} AS IDENTITY (\n{body}\n){match.group('not') or ''},"
        text = text[: match.start()] + folded + text[match.end() :]
    # The installer creates these triggers for every public table, including DbUp's journal.
    text = re.sub(r"^CREATE TRIGGER agent_read_revision_(changed|truncated) .* EXECUTE FUNCTION public\.bump_agent_read_revision\(\);\n", "", text, flags=re.M)
    text = inline_constraints(text)
    text = re.sub(r"\n{3,}", "\n\n", text)
    return text.strip() + "\n"


def catalog(path: str) -> dict[str, tuple[str, bool]]:
    text = open(path, encoding="utf-8").read()
    rows = re.findall(r"\(\"([a-z_.]+)\",\s*\"([^\"]+)\",\s*(true|false)\)", text)
    if not rows:
        raise SystemExit("no permissions parsed from the catalog")
    return {code: (label, scoped == "true") for code, label, scoped in rows}


def database_permissions() -> dict[str, tuple[str, bool]]:
    rows = subprocess.run(
        ["psql", "-X", "-qAt", "-F", "|", "-c", "SELECT code,label,scoped FROM permissions ORDER BY code"],
        check=True,
        capture_output=True,
        text=True,
    ).stdout
    seen: dict[str, tuple[str, bool]] = {}
    for line in rows.splitlines():
        code, label, scoped = line.split("|")
        seen[code] = (label, scoped == "t")
    return seen


def seed(items: dict[str, tuple[str, bool]]) -> str:
    lines = [
        f"INSERT INTO public.permissions VALUES ('{code}', '{label.replace(chr(39), chr(39) * 2)}', "
        f"{'true' if scoped else 'false'});"
        for code, (label, scoped) in sorted(items.items())
    ]
    return "\n".join(lines) + "\n"


def main() -> None:
    dump, source, out = sys.argv[1], sys.argv[2], sys.argv[3]
    expected, live = catalog(source), database_permissions()
    if expected != live:
        only_live = sorted(set(live) - set(expected))
        only_catalog = sorted(set(expected) - set(live))
        drift = sorted(code for code in set(expected) & set(live) if expected[code] != live[code])
        raise SystemExit(
            f"permission seed differs: only-in-database={only_live} only-in-catalog={only_catalog} label/scope drift={drift}"
        )
    body = clean(open(dump, encoding="utf-8").read())
    header = (
        "-- MonoFlow 1.0 | PostgreSQL 18 + pgvector | 2026-12-31\n"
        "-- Fresh databases only. DbUp manages the journal and runs this script in one transaction.\n"
        "-- Built-in permissions and the read counter only. No users, tenants, secrets or business data.\n"
        "SET LOCAL check_function_bodies = false;\n"
        "SET LOCAL search_path = public;\n"
    )
    if "CREATE EXTENSION IF NOT EXISTS vector" not in body or "schemaversions" in body:
        raise SystemExit("expected a clean schema-only dump with vector and without the DbUp journal")
    result = header + body + "\n" + seed(expected)
    data = [line for line in result.splitlines() if line.startswith(("INSERT INTO", "COPY"))]
    if any(not line.startswith("INSERT INTO public.permissions ") for line in data):
        raise SystemExit("baseline carries data rows other than permissions")
    result += (
        "\n-- Initialize the counter independently of any activity in the source database.\n"
        "INSERT INTO public.agent_read_revision_base (revision) VALUES (0);\n"
        "SELECT public.ensure_agent_read_revision_triggers();\n"
    )
    open(out, "w", encoding="utf-8").write(result)
    print(f"tables={result.count('CREATE TABLE public.')} permissions={len(data)} alter={len(re.findall(chr(10) + 'ALTER TABLE', result))}")


if __name__ == "__main__":
    main()
