"""Record the DISTINCT ON and SELECT ALL corpus with the PostgreSQL 16.15 oracle."""

import random
import subprocess
from pathlib import Path


def corpus():
    randomizer = random.Random(1793)
    data = [(1, "NULL", "2", "'A'"), (2, "1", "NULL", "'a'"), (3, "1", "NULL", "'a'"),
            (4, "2", "1", "'B'"), (5, "2", "1", "'b'"), (6, "NULL", "2", "NULL")]
    for row_id in range(7, 24):
        data.append((row_id, randomizer.choice(["0", "1", "2", "NULL"]),
                     randomizer.choice(["0", "1", "2", "NULL"]),
                     randomizer.choice(["'A'", "'a'", "'B'", "'b'", "NULL"])))
    setup = [
        "CREATE TABLE votes(k INT,id INT)",
        "INSERT INTO votes VALUES (1,1),(1,2),(2,3),(2,4)",
        "CREATE SEQUENCE picked_values",
        "CREATE TABLE points(id INT PRIMARY KEY,k INT,v INT,label TEXT)",
        "INSERT INTO points VALUES " + ",".join("(" + ",".join(map(str, row)) + ")" for row in data),
    ]
    cases = []

    def add(sql, mode="ordered", state="00000", code="", span="", departure="", control=""):
        cases.append((sql, mode, state, code, span, departure, control))

    # Vary key references, direction, tie breakers, predicates and pagination independently.
    for _ in range(32):
        key, projection, order = randomizer.choice([
            ("k", "k,id,v", "k"),
            ("bucket", "k AS bucket,id,v", "1"),
            ("1", "k AS bucket,id,v", "bucket"),
            ("k + 1", "k + 1 AS bucket,id,v", "k + 1"),
            ("k,v", "k,v,id", "v"),
            ("k,k,v", "k,v,id", "k"),
        ])
        direction = randomizer.choice(["ASC NULLS LAST", "DESC NULLS FIRST"])
        ordering = order + " " + direction
        if "," in key:
            ordering += (",k" if order == "v" else ",v") + " NULLS FIRST"
        ordering += randomizer.choice([",id DESC", ",id ASC"])
        start = randomizer.randrange(5)
        limit = randomizer.randrange(1, 6)
        offset = randomizer.randrange(3)
        add(f"SELECT DISTINCT ON ({key}) {projection} FROM points WHERE id>{start} "
            f"ORDER BY {ordering} LIMIT {limit} OFFSET {offset}")

    for coll in ["binary", "case_insensitive"]:
        add(f"SELECT DISTINCT ON (label COLLATE {coll}) label,id FROM points "
            f"ORDER BY label COLLATE {coll} ASC NULLS FIRST,id DESC")
    # A FULL USING column has its own value for unmatched rows on either side.
    add("SELECT DISTINCT ON (1) k FROM points a FULL JOIN points b USING(k) ORDER BY k NULLS FIRST")
    add("SELECT DISTINCT ON (1) * FROM points a FULL JOIN points b USING(k) "
        "ORDER BY k NULLS FIRST,a.id NULLS FIRST,b.id NULLS FIRST")
    add("SELECT DISTINCT ON (k) k FROM points a FULL JOIN points b USING(k) ORDER BY a.k NULLS FIRST",
        state="42P10", code="CS01074", span="a.k")
    # SQL92 ordinals and aliases refer to target-list entries, even when two entries show the same expression.
    add("SELECT DISTINCT ON (x) k AS x,k AS y FROM points ORDER BY y NULLS FIRST",
        state="42P10", code="CS01074", span="y")
    add("SELECT DISTINCT ON (1) k AS x,k AS y FROM points ORDER BY 2 NULLS FIRST",
        state="42P10", code="CS01074", span="2")
    add("SELECT DISTINCT ON (k) k AS x,k AS y FROM points ORDER BY y NULLS FIRST",
        state="42P10", code="CS01074", span="y")
    add("SELECT DISTINCT ON (k) k AS x,k AS y FROM points ORDER BY x NULLS FIRST")
    add("SELECT DISTINCT ON (k) v AS k,id FROM points ORDER BY 1 NULLS LAST,id DESC")
    add("SELECT DISTINCT ON (points.k) v AS k,id FROM points ORDER BY points.k NULLS LAST,id DESC")
    add("SELECT DISTINCT ON (k+1) k+1 AS bucket,id FROM points ORDER BY bucket NULLS LAST,id DESC")
    add("SELECT DISTINCT ON (rn) id,ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) AS rn FROM points "
        "ORDER BY rn,id DESC")
    add("SELECT DISTINCT ON (k+01) k,id FROM points ORDER BY k+1 NULLS FIRST,id DESC")
    add("SELECT DISTINCT ON (+1) k,id FROM points ORDER BY k NULLS FIRST,id DESC", state="42P10",
        departure="signed-ordinal", control="SELECT DISTINCT ON (1) k,id FROM points ORDER BY k NULLS FIRST,id DESC")
    add("SELECT DISTINCT ON (k::INT) k,id FROM points ORDER BY k NULLS FIRST,id DESC",
        code="CS01074", span="k", departure="cast-identity")
    add("SELECT DISTINCT ON (001.0+k) id FROM points ORDER BY 1.0+k NULLS FIRST,id DESC")
    add("SELECT DISTINCT ON (k+1.00) id FROM points ORDER BY k+1.0 NULLS FIRST,id DESC",
        state="42P10", code="CS01074", span="k+1.0")
    add("SELECT DISTINCT ON (k,k) k,id FROM points ORDER BY k NULLS LAST,id DESC,k DESC NULLS LAST")
    add("SELECT DISTINCT ON (k,v) k,v FROM points WHERE v IS NOT NULL ORDER BY k NULLS LAST", "multiset")
    add("SELECT DISTINCT ON (1+1) id FROM points ORDER BY 1+1,id DESC")
    add("SELECT DISTINCT ON (k) k,id,label FROM points", "keys1")
    add("SELECT DISTINCT ON (k,v) k,v,label,id FROM points", "keys2")
    add("SELECT DISTINCT ON (2) * FROM points ORDER BY k NULLS FIRST,id DESC")
    add("SELECT DISTINCT ON (k) k,v,COUNT(*) AS n FROM points GROUP BY k,v HAVING COUNT(*)>1 "
        "ORDER BY k NULLS LAST,n DESC,v NULLS FIRST")
    add("SELECT DISTINCT ON (1) COUNT(*) AS n FROM points ORDER BY n")
    add("SELECT DISTINCT ON (k) k,id,ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) AS rn FROM points "
        "ORDER BY k NULLS LAST,rn DESC")
    add("SELECT DISTINCT ON (k) k,id,(SELECT MAX(v) FROM points) AS peak FROM points "
        "ORDER BY k NULLS FIRST,id DESC")
    add("SELECT DISTINCT ON (k) nextval('picked_values'),k,id FROM votes "
        "ORDER BY k NULLS FIRST,id NULLS FIRST LIMIT 1 OFFSET 1",
        departure="volatile-projection",
        control="SELECT DISTINCT ON (k) id,k,id FROM votes "
                "ORDER BY k NULLS FIRST,id NULLS FIRST LIMIT 1 OFFSET 1")
    add("SELECT currval('picked_values')", departure="volatile-projection", control="SELECT COUNT(*) FROM votes")
    add("SELECT DISTINCT ON (k) (SELECT 1/(votes.id-2)),k,id FROM votes ORDER BY k NULLS FIRST,id NULLS FIRST",
        state="22012", code="CS02001")
    body = "SELECT DISTINCT ON (k) k,id FROM points ORDER BY k NULLS LAST,id DESC"
    add(f"SELECT q.k,q.id FROM ({body}) q ORDER BY q.k NULLS LAST")
    add(f"WITH q AS ({body}) SELECT k,id FROM q ORDER BY k NULLS LAST")
    add("SELECT g.id,q.id FROM points g CROSS JOIN LATERAL (SELECT DISTINCT ON (p.k) p.id FROM points p "
        "WHERE p.k=g.k ORDER BY p.k NULLS FIRST,p.id DESC) q ORDER BY g.id,q.id")
    add("SELECT g.id,(SELECT DISTINCT ON (p.k) p.id FROM points p WHERE p.k=g.k "
        "ORDER BY p.k NULLS FIRST,p.id DESC) AS picked FROM points g ORDER BY g.id")
    add("SELECT DISTINCT ON (k) k FROM points UNION ALL SELECT -2 ORDER BY 1 NULLS LAST")
    add("SELECT -2 AS k UNION ALL SELECT DISTINCT ON (k) k FROM points ORDER BY 1 NULLS LAST")
    add("(SELECT DISTINCT ON (k) id FROM points ORDER BY k NULLS FIRST,id DESC LIMIT 2) "
        "UNION ALL SELECT -2 ORDER BY 1")
    # The view's PostgreSQL rows are also compared after the engine reopens its durable image.
    setup.append("CREATE VIEW picked AS " + body)
    setup.append("CREATE VIEW kept AS SELECT ALL k,id FROM points")
    add("SELECT k,id FROM picked ORDER BY k NULLS LAST", "view")
    add("SELECT k,id FROM kept ORDER BY id", "view")

    # For every explicit default, the replay also compares the implicit spelling's rows and EXPLAIN.
    for sql in [
        "SELECT ALL k,id FROM points ORDER BY k NULLS LAST,id",
        "SELECT q.k FROM (SELECT ALL k,id FROM points) q ORDER BY q.id",
        "WITH q AS (SELECT ALL k,id FROM points) SELECT k FROM q ORDER BY id",
        "SELECT g.id,q.id FROM points g CROSS JOIN LATERAL "
        "(SELECT ALL id FROM points p WHERE p.k=g.k) q ORDER BY g.id,q.id",
        "SELECT g.id,(SELECT ALL p.k FROM points p WHERE p.id=g.id) FROM points g ORDER BY g.id",
        "SELECT ALL k FROM points UNION ALL SELECT -2 ORDER BY 1 NULLS LAST",
        "SELECT -2 AS k UNION ALL SELECT ALL k FROM points ORDER BY 1 NULLS LAST",
        "SELECT ALL k,COUNT(*) AS n FROM points GROUP BY k HAVING COUNT(*)>1 ORDER BY k NULLS LAST",
        "SELECT ALL id,ROW_NUMBER() OVER (PARTITION BY k ORDER BY id) AS rn FROM points ORDER BY id",
    ]:
        add(sql, "all")

    # Store the PostgreSQL outcome independently from the engine condition and error location.
    for key, ordering, offender in [
        ("k", "id", "id"),
        ("k,v", "k NULLS FIRST,id", "id"),
        ("k,v", "v NULLS LAST,id,k NULLS FIRST", "id"),
        ("k,k,v", "k NULLS LAST,k NULLS FIRST,id", "id"),
        ("1+1", "id", "id"),
        ("k+1", "k+2 NULLS LAST,id", "k+2"),
        ("label COLLATE case_insensitive", "label COLLATE binary NULLS FIRST,id", "label COLLATE binary"),
    ]:
        add(f"SELECT DISTINCT ON ({key}) k,v,id FROM points ORDER BY {ordering}",
            state="42P10", code="CS01074", span=offender)
    for ordinal, state in [("0", "42P10"), ("-1", "42P10"), ("3", "42P10"), ("1.0", "42601")]:
        add(f"SELECT DISTINCT ON ({ordinal}) id,k FROM points", state=state, code="CS02018")
    add("SELECT DISTINCT ON (q) id AS q,k AS q FROM points", state="42702", code="CS01019")
    add("SELECT DISTINCT ON (q) k AS q,k AS q FROM points ORDER BY q NULLS LAST",
        code="CS01019", departure="ambiguous-alias")
    add("SELECT DISTINCT ON () k FROM points", state="42601", code="CS00003")
    add("SELECT DISTINCT ON (k) ALL k FROM points", state="42601", code="CS00003")
    add("SELECT ALL DISTINCT ON (k) k FROM points", state="42601", code="CS00003")
    add("SELECT DISTINCT ON (bucket+1) k AS bucket,id FROM points ORDER BY bucket+1 NULLS FIRST,id",
        state="42703", departure="nested-alias",
        control="SELECT DISTINCT ON (k+1) k AS bucket,id FROM points ORDER BY k+1 NULLS FIRST,id")
    add("SELECT DISTINCT ON ('x') id FROM points ORDER BY 'x',id DESC",
        state="42601", departure="literal", control="SELECT id FROM points ORDER BY id DESC LIMIT 1")
    add('SELECT DISTINCT on FROM (SELECT 9 AS "on") t', state="42601", departure="identifier",
        control='SELECT DISTINCT "on" FROM (SELECT 9 AS "on") t')
    add('SELECT DISTINCT all FROM (SELECT 8 AS "all") t', state="42601", departure="identifier",
        control='SELECT DISTINCT "all" FROM (SELECT 8 AS "all") t')
    add('SELECT DISTINCT "on"(id) FROM points', state="42883", code="CS01016")
    add("SELECT DISTINCT ALL", state="42601", code="CS01015", departure="identifier")
    for spelling in ["ALL", "all"]:
        add(f"SELECT {spelling} FROM points", code="CS00003", departure="empty-target-list")
    return setup, cases


def for_postgres(sql):
    # Binary codepoint and case-insensitive equality over this fixture's ASCII alphabet.
    return sql.replace("COLLATE binary", 'COLLATE "C"').replace(
        "COLLATE case_insensitive", "COLLATE pg_temp.case_insensitive")


def record():
    setup, cases = corpus()
    commands = [r"\set ON_ERROR_STOP on", "SELECT version();"]
    for sql in setup:
        commands.append(for_postgres(sql).replace("CREATE TABLE ", "CREATE TEMP TABLE ", 1)
                        .replace("CREATE VIEW ", "CREATE TEMP VIEW ", 1)
                        .replace("CREATE SEQUENCE ", "CREATE TEMP SEQUENCE ", 1) + ";")
    commands.append("CREATE COLLATION pg_temp.case_insensitive "
                    "(provider=icu,locale='und-u-ks-level2',deterministic=false);")
    commands.append(r"\set ON_ERROR_STOP off")
    for sql, _, _, _, _, _, control in cases:
        for statement in ([sql, control] if control else [sql]):
            commands += [r"\echo BEGIN", for_postgres(statement) + ";", r"\echo END :SQLSTATE"]
    commands += [r"\set ON_ERROR_STOP on", "DROP VIEW pg_temp.picked,pg_temp.kept;",
                 "DROP COLLATION pg_temp.case_insensitive;", "DROP TABLE pg_temp.points,pg_temp.votes;",
                 "DROP SEQUENCE pg_temp.picked_values;", r"\echo CLEANED"]
    process = subprocess.run(
        ["psql", "-X", "--no-password", "-qAt", "-F", ",", "-P", "null=NULL",
         "-h", "127.0.0.1", "-U", "oracle", "-d", "lateral_oracle"],
        input="\n".join(commands) + "\n", text=True, capture_output=True, check=True)
    output = iter(process.stdout.splitlines())
    version = next(output)
    assert version.startswith("PostgreSQL 16.15 ")

    def answer(sql, expected_state):
        assert next(output) == "BEGIN"
        rows = []
        for line in output:
            if line.startswith("END "):
                state = line.split()[1]
                if state != expected_state:
                    raise ValueError(f"{sql} expected {expected_state}, received {state}\n{process.stderr}")
                return rows
            rows.append(line)
        raise ValueError(f"No PostgreSQL answer for {sql}")

    fixture = [f"# {version}", "# seed=1793; comparison, PostgreSQL SQLSTATE, engine code, "
               "offending ORDER BY expression, departure, PostgreSQL rows, control rows, SQL"]
    fixture.extend("# setup\t" + sql for sql in setup)
    for sql, mode, state, code, span, departure, control in cases:
        rows = answer(sql, state)
        control_rows = answer(control, "00000") if control else []
        if mode.startswith("keys"):
            width = int(mode[4:])
            rows = sorted(",".join(row.split(",")[:width]) for row in rows)
        if mode == "multiset":
            rows.sort()
        fixture.append("\t".join([mode, state, code, span, departure,
                                  ";".join(rows), ";".join(control_rows), sql]))
    assert next(output) == "CLEANED"
    Path(__file__).with_name("DistinctOnPostgres16_15.tsv").write_text("\n".join(fixture) + "\n", encoding="utf-8")


if __name__ == "__main__":
    record()
