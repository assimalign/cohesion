"""Regenerate LateralPostgres16_15.tsv with Python 3 and the local PostgreSQL oracle."""

import random
import subprocess
from pathlib import Path


def corpus():
    randomizer = random.Random(1792)
    groups = [(1, 0), (2, 1), (3, 1), (4, 2), (5, None), (6, 9)]
    points = [(1, 0, 2), (2, 0, 2), (3, None, None), (4, 1, None)]
    for pid in range(5, 20):
        points.append((pid, randomizer.choice([0, 1, 2, None]), randomizer.choice([0, 1, 2, 3, None])))

    def values(rows):
        return ",".join("(" + ",".join("NULL" if cell is None else str(cell) for cell in row) + ")" for row in rows)

    setup = [
        "CREATE TABLE lat_groups(id INT PRIMARY KEY,k INT)",
        "CREATE TABLE lat_points(pid INT PRIMARY KEY,k INT,v INT)",
        "INSERT INTO lat_groups VALUES " + values(groups),
        "INSERT INTO lat_points VALUES " + values(points),
    ]
    cases = {}

    def add(query, ordered=False, state="00000", code="", span="", departure="", control=""):
        cases[query] = (ordered, state, code, span, departure, control)

    for seed in range(4):
        limit = randomizer.randint(1, 3)
        offset = randomizer.randint(0, 2)
        where = f"FROM lat_points p WHERE p.k=g.k AND p.pid>{seed}"
        bodies = [
            f"SELECT p.v {where}",
            f"SELECT DISTINCT p.v {where}",
            f"SELECT COUNT(*) {where}",
            f"SELECT SUM(p.pid) {where} GROUP BY p.v",
            f"SELECT p.v {where} ORDER BY p.v DESC NULLS LAST,p.pid LIMIT {limit} OFFSET {offset}",
            f"SELECT p.v {where} UNION ALL SELECT g.k+{seed}",
            f"SELECT r.n FROM (SELECT p.v AS n {where}) r WHERE r.n>=g.k",
            f"SELECT g.id+{seed} WHERE g.k IS NOT NULL",
        ]
        for body in bodies:
            for operator, predicate in [
                (",", ""), (" CROSS JOIN", ""), (" JOIN", " ON TRUE"),
                (" INNER JOIN", " ON x.n>=g.k"), (" LEFT JOIN", " ON TRUE"),
                (" LEFT OUTER JOIN", " ON x.n<g.id"),
            ]:
                ordered = randomizer.choice([False, True])
                query = f"SELECT g.id,x.n FROM lat_groups g{operator} LATERAL ({body}) AS x(n){predicate}"
                add(query + (" ORDER BY g.id,x.n NULLS LAST" if ordered else ""), ordered)

    for query in [
        "SELECT x.n FROM LATERAL (SELECT 7 AS n) x",
        "SELECT x.id FROM lat_groups g CROSS JOIN LATERAL (SELECT g.id) x",
        "SELECT x.id,x.k FROM lat_groups g CROSS JOIN LATERAL (SELECT g.*) x",
        "SELECT x.n FROM lat_groups g,lat_points p JOIN LATERAL (SELECT g.id+p.pid AS n) x ON TRUE",
        "SELECT g.id,x.n FROM lat_groups g CROSS JOIN LATERAL (SELECT x2.n FROM lat_points p CROSS JOIN LATERAL (SELECT g.id+p.pid AS n) x2 WHERE p.k=g.k) x",
        "SELECT g.id,(SELECT x.n FROM lat_points p CROSS JOIN LATERAL (SELECT g.id+p.pid AS n) x WHERE p.pid=g.id) FROM lat_groups g",
        "SELECT g.id,(SELECT x.n FROM lat_points p CROSS JOIN LATERAL (SELECT k AS n) x WHERE p.pid=g.id) FROM lat_groups g",
        "SELECT g.id FROM lat_groups g WHERE EXISTS(SELECT p.pid FROM lat_points p CROSS JOIN LATERAL (SELECT p.v+g.id AS n) x WHERE x.n=g.k)",
        "WITH q AS (SELECT g.id,x.n FROM lat_groups g LEFT JOIN LATERAL (SELECT p.v AS n FROM lat_points p WHERE p.k=g.k) x ON x.n>g.id) SELECT q.id,q.n FROM q",
        "SELECT g.id FROM lat_groups g UNION ALL SELECT x.n FROM lat_points p CROSS JOIN LATERAL (SELECT p.v AS n) x",
        "SELECT d.n FROM (SELECT x.n FROM lat_points p CROSS JOIN LATERAL (SELECT p.v AS n) x) d",
        "SELECT g.id,q.n FROM lat_groups g,(lat_points p JOIN LATERAL (SELECT g.id+p.pid AS n) x ON TRUE) AS q",
        "SELECT g.id,p.pid,x.n FROM lat_groups g LEFT JOIN (lat_points p CROSS JOIN LATERAL (SELECT g.id+p.pid AS n) x) ON p.k=g.k",
        "SELECT g.id,p.pid,x.n FROM (lat_groups g JOIN lat_points p ON g.k=p.k) LEFT JOIN LATERAL (SELECT g.id+p.pid AS n) x ON x.n>4",
        "SELECT g.id,x.n FROM lat_groups g,(lat_points p RIGHT JOIN LATERAL (SELECT g.id AS n) x ON p.pid=x.n)",
        "SELECT g.id,p.pid,x.n FROM lat_groups g LEFT JOIN lat_points p USING(k) CROSS JOIN LATERAL (SELECT k AS n) x",
        "SELECT g.id,p.pid,x.n FROM lat_groups g FULL JOIN lat_points p USING(k) CROSS JOIN LATERAL (SELECT k AS n) x",
        "SELECT g.id,p.pid,x.n,x.r FROM lat_groups g NATURAL LEFT JOIN lat_points p CROSS JOIN LATERAL (SELECT k AS n,p.k AS r) x",
        "SELECT g.id,x.n FROM lat_groups g RIGHT JOIN LATERAL (SELECT DISTINCT p.k AS n FROM lat_points p) x ON g.k=x.n",
        "SELECT g.id,x.n FROM lat_groups g FULL JOIN LATERAL (SELECT DISTINCT p.k AS n FROM lat_points p) x ON g.k=x.n",
        "SELECT g.id,x.n FROM lat_groups g CROSS JOIN LATERAL (SELECT a.pid AS n FROM lat_points a JOIN lat_points b ON a.pid=b.pid JOIN lat_groups c ON c.id=a.pid) x",
    ]:
        add(query)
    add("SELECT DISTINCT x.n FROM lat_groups g CROSS JOIN LATERAL (SELECT p.v AS n FROM lat_points p WHERE p.k=g.k) x ORDER BY x.n NULLS LAST LIMIT 2 OFFSET 1", True)
    for kind in ["RIGHT", "FULL"]:
        add(f"SELECT x.n FROM lat_groups g {kind} JOIN LATERAL (SELECT g.k AS n) x ON g.k=x.n",
            state="42P10", code="CS01072", span="g.k")
        add(f"SELECT x.n FROM LATERAL (SELECT g.k AS n) x {kind} JOIN lat_groups g ON g.k=x.n",
            state="42P01", code="CS01015", span="g.k")
    add("SELECT x.n FROM LATERAL (SELECT g.id AS n) x,lat_groups g", state="42P01", code="CS01015", span="g.id")
    add("SELECT x.n FROM lat_groups g CROSS JOIN (SELECT g.id AS n) x", state="42P01", code="CS01073", span="g.id")
    add("SELECT x.n FROM lat_groups g CROSS JOIN lat_points p CROSS JOIN LATERAL (SELECT k AS n) x",
        state="42702", code="CS01015", span="k")
    add("SELECT * FROM LATERAL (lat_groups g JOIN lat_points p ON g.k=p.k) x",
        state="42601", code="CS00013", span="LATERAL")
    for query in [
        "UPDATE lat_groups SET k=1 FROM LATERAL (SELECT 1 AS n) x WHERE FALSE",
        "DELETE FROM lat_groups USING LATERAL (SELECT 1 AS n) x WHERE FALSE",
        "MERGE INTO lat_groups g USING LATERAL (SELECT 1 AS n) x ON g.id=x.n WHEN MATCHED THEN DO NOTHING",
    ]:
        add(query, code="CK00001", span="LATERAL", departure="direct-dml")
    add("SELECT x.n FROM LATERAL generate_series(1,2) x(n)", code="CS00013", span="LATERAL", departure="function")
    add("SELECT * FROM LATERAL (SELECT 7 AS n)", code="CS00003", departure="alias-required")
    add("SELECT x.a,x.b FROM LATERAL (SELECT 1 AS n,2 AS b) x(a)", code="CS05013", departure="alias-width")
    add('SELECT lateral FROM (SELECT 17 AS "lateral") q', state="42601", departure="identifier",
        control='SELECT "lateral" FROM (SELECT 17 AS "lateral") q')
    return setup, cases


def record():
    setup, cases = corpus()
    commands = [r"\set ON_ERROR_STOP on", "SELECT version();"]
    commands.extend(sql.replace("CREATE TABLE ", "CREATE TEMP TABLE ", 1) + ";" for sql in setup)
    commands.append(r"\set ON_ERROR_STOP off")
    queries = list(cases)
    controls = {control for _, _, _, _, _, control in cases.values() if control}
    for index, query in enumerate(queries + sorted(controls)):
        commands.extend([rf"\echo BEGIN {index}", query + ";", r"\echo END :SQLSTATE"])
    commands.extend([r"\set ON_ERROR_STOP on", "DROP TABLE pg_temp.lat_groups,pg_temp.lat_points;", r"\echo CLEANED"])
    process = subprocess.run(
        ["psql", "-X", "--no-password", "-qAt", "-F", ",", "-P", "null=NULL",
         "host=127.0.0.1 port=5432 dbname=lateral_oracle user=oracle"],
        input="\n".join(commands) + "\n", text=True, capture_output=True, check=True,
    )
    output = iter(process.stdout.splitlines())
    version = next(output)
    answers = {}
    for index, query in enumerate(queries + sorted(controls)):
        assert next(output) == f"BEGIN {index}"
        rows = []
        for line in output:
            if line.startswith("END "):
                answers[query] = (line.split()[1], rows)
                break
            rows.append(line)
    assert next(output) == "CLEANED"
    assert version.startswith("PostgreSQL 16.15 ")
    fixture = [f"# {version}", "# seed=1792; id, comparison, SQLSTATE, engine code, source span, departure, rows, SQL"]
    fixture.extend("# setup\t" + sql for sql in setup)
    for index, (query, (ordered, state, code, span, departure, control)) in enumerate(cases.items()):
        observed, rows = answers[query]
        if observed != state:
            raise ValueError(f"case {index} {query}: expected SQLSTATE {state}, received {observed}\n{process.stderr}")
        if control:
            assert answers[control][0] == "00000"
            rows = answers[control][1]
        fixture.append("\t".join([str(index), "ordered" if ordered else "multiset", observed, code, span, departure,
                                  ";".join(rows if ordered else sorted(rows)), query]))
    Path(__file__).with_name("LateralPostgres16_15.tsv").write_text("\n".join(fixture) + "\n", encoding="utf-8")


if __name__ == "__main__":
    record()
