"""Record scalar regex calls from a PostgreSQL 16 server selected by psql's usual connection settings."""

import json
from pathlib import Path
import random
import re
import subprocess


def literal(value):
    if value is None:
        return "NULL"
    if isinstance(value, int):
        return str(value)
    return "'" + value.replace("'", "''") + "'"


def corpus():
    cases = {}

    def add(function, *arguments, departure=None):
        sql = "SELECT regexp_" + function + "(" + ", ".join(map(literal, arguments)) + ")"
        cases[sql] = departure

    def five(subject, pattern, flags="", *, departures=None):
        overrides = departures or {}
        for name, tail in [("like", (flags,)), ("count", (1, flags)),
                           ("instr", (1, 1, 1, flags)), ("substr", (1, 1, flags)),
                           ("replace", (r"<\&>", 1, 0, flags))]:
            add(name, subject, pattern, *tail, departure=overrides.get(name))

    # Generate unambiguous cases independently of either matcher's result.
    rng = random.Random(1797)
    for subject in ["", "a", "ab", "bbb", "áÉ", "e\u0301", "a😀𐐨", "雪🙃雪", "a\nb", "\n", "ab a"]:
        for pattern in rng.sample(["", "a+", "(b)", ".?", "[[:alpha:]]", "😀", r"\m", "^", "$",
                                   "[^x]", "(?:b|á)+", "(a)?b"], 6):
            five(subject, pattern, rng.choice(["", "c", "i", "n", "s", "p", "w", "m"]))

    # The result of an unanchored call still uses offsets in the full original string.
    for start in [1, 2, 3, 4, 5, 2147483647]:
        for pattern in ["", ".", "$", "^", r"\m"]:
            for n in [1, 2]:
                add("instr", "😀a雪", pattern, start, n, n - 1)
                add("substr", "😀a雪", pattern, start, n)
            add("count", "😀a雪", pattern, start)
            add("replace", "😀a雪", pattern, "/", start)
            add("replace", "😀a雪", pattern, "/", start, 0)

    # Every arity and every nullable argument position, including both fourth-argument overloads.
    signatures = [("like", ["Aba", "a", "i"]), ("count", ["Aba", "a", 1, "i"]),
                  ("instr", ["Aba", "(a)", 1, 2, 1, "i", 1]),
                  ("substr", ["Aba", "(a)", 1, 2, "i", 1]),
                  ("replace", ["Aba", "a", "!", 1, 1, "ig"]),
                  ("replace", ["Aba", "a", "!", "ig"])]
    for name, args in signatures:
        for arity in range(3 if name == "replace" else 2, len(args) + 1):
            add(name, *args[:arity])
        for i in range(len(args)):
            add(name, *args[:i], None, *args[i + 1:])

    for flag in ["s", "n", "m", "p", "w", "wn", "nw", "ps", "sw", ""]:
        for pattern in [r"^b", "a$", "a.b", "[^q]"]:
            five("a\nb\n", pattern, flag)
    for subject, pattern, flags in [
            ("É", "é", "i"), ("𐐀", "𐐨", "i"), ("A", "a", "ci"), ("A", "a", "ic"),
            ("ab", "a b", "x"), ("ab", "a b", "xt"), ("ab", "a b", "tx"),
            ("a.b", "a.b", "q"), ("***=a", "***=a", "q"), ("A.", "a.", "qi"),
            ("a.", "a.", "bq"), ("a.", "a.", "eq"), ("A", "(?i)a", "c"),
            ("A", "(?c)a", "i"), ("aa", "a+", "b"), ("aa", "a+", "e")]:
        five(subject, pattern, flags, departures=dict.fromkeys(
            ["like", "count", "instr", "substr", "replace"], {"code": "CS02089"}) if flags in ("b", "e") else None)

    for subject, pattern in [("𐐀ab😀", "(a)(b)(😀)"), ("b", "(a)?b"), ("b", "()(b)"),
                             ("abcabc", "(a(?:b(c)))"), ("zzz", "zz"), ("a", "(a)+")]:
        for group in [0, 1, 2, 3, 9, 2147483647]:
            add("instr", subject, pattern, 1, 1, 0, "", group)
            add("instr", subject, pattern, 1, 1, 1, "", group)
            add("substr", subject, pattern, 1, 1, "", group)
        for replacement in [r"\1-\2-\3", r"\9\&\\", r"\z\0", r"\12", "end\\", ""]:
            add("replace", subject, pattern, replacement, "g")

    for pattern in ["", ".?", "a*", "(a)?"]:
        five("aa😀", pattern)
    five("aa", "a|aa", departures={"count": 2, "instr": 2, "substr": "a", "replace": "<a><a>"})
    five("aaaa", "a+a+?")
    five("a", r"(?:\m|a)*", departures=dict.fromkeys(
        ["count", "instr", "substr", "replace"], {"code": "CS02085"}))
    five("a", r"\m|a", departures={"instr": 1, "substr": "", "replace": "<>a"})
    five("a", r"a|\m")
    for pattern in [r"(?:\m){0}", r"(?:\m){1}", r"(?:\ma)+"]:
        add("substr", "a", pattern)
    for pattern in [r"(?:^|a)*", r"(?:\m|a){0,1}"]:
        add("substr", "a", pattern, departure="")
    # PostgreSQL takes the greedy first quantifier's preference for the entire branch.
    five("aaaa", "a+?a+", departures={"count": 1, "instr": 5, "substr": "aaaa", "replace": "<aaaa>"})
    # PostgreSQL chooses the longest first group among equal whole matches.
    add("substr", "aa", "(a|aa)(a?)", 1, 1, "", 1, departure="a")
    add("replace", "aa", "(a|aa)(a?)", r"[\1,\2]", departure="[a,a]")
    # The optional nested capture last participated in the first iteration only.
    add("substr", "aba", "(a(b)?)+", 1, 1, "", 2, departure="b")
    add("replace", "aba", "(a(b)?)+", r"[\1,\2]", departure="[a,b]")
    five("\u0345", "[[:alpha:]]", departures={"like": False, "count": 0, "instr": 0,
                                          "substr": {"value": None}, "replace": "\u0345"})
    # Examples from PostgreSQL 16, section 9.7.3, POSIX Regular Expressions.
    add("count", "ABCABCAXYaxy", "A.")
    add("count", "ABCABCAXYaxy", "A.", 1, "i")
    add("instr", "number of your street, town zip, FR", "[^,]+", 1, 2)
    add("instr", "ABCDEFGHI", "(c..)(...)", 1, 1, 0, "i", 2)
    add("like", "Hello World", "world")
    add("like", "Hello World", "world", "i")
    add("replace", "foobarbaz", "b..", "X")
    add("replace", "foobarbaz", "b..", "X", "g")
    add("replace", "foobarbaz", "b(..)", r"X\1Y", "g")
    add("replace", "A PostgreSQL function", "a|e|i|o|u", "X", 1, 0, "i")
    add("replace", "A PostgreSQL function", "a|e|i|o|u", "X", 1, 3, "i")
    add("substr", "number of your street, town zip, FR", "[^,]+", 1, 2)
    add("substr", "ABCDEFGHI", "(c..)(...)", 1, 1, "i", 2)
    add("count", "abc", "a", "1", departure={"code": "CS01006"})
    for sql in [
            "SELECT regexp_count('abc', 'a', '1'::INTEGER)",
            "SELECT regexp_like('x'::CHAR(4), '^x$')",
            "SELECT regexp_count('x'::CHAR(4), '.')",
            "SELECT regexp_like('x', '^x$'::CHAR(7))",
            "SELECT regexp_like(NULL::TEXT, '(')",
            "SELECT regexp_substr('x', '(', 1, NULL::INTEGER, 'bogus')",
            "SELECT regexp_replace('x', '(', NULL, 'bogus')",
            "SELECT regexp_instr(NULL::TEXT, '.', 0, 0, -1, 'g', -1)",
            "SELECT regexp_replace('a', '(a)', 'ABC', NULL::INTEGER)",
            "SELECT regexp_replace('a', '(a)', 'ABC', NULL::TEXT)",
            "SELECT regexp_like('bad', 'a', NULL::TEXT)"]:
        cases[sql] = None
    # Replay each distinct ARE subject, pattern and case mode from the operator corpus.
    # Negation changes the Boolean result of the operator but adds no scalar call.
    source = Path(__file__).with_name("RegexPostgres16_15.tsv")
    operand = r"(NULL::TEXT|'(?:''|[^'])*')"
    def value(operand):
        return None if operand == "NULL::TEXT" else operand[1:-1].replace("''", "'")
    for line in source.read_text(encoding="utf-8").splitlines():
        if line.startswith("#"):
            continue
        query = json.loads(line.split("\t")[2])
        match = re.fullmatch("SELECT " + operand + r" (!?~\*?) " + operand, query)
        if match is None:
            continue
        subject, operator, pattern = match.groups()
        subject, pattern = value(subject), value(pattern)
        departures = None
        if subject == "ab" and pattern == "a|ab":
            departures = {"instr": 2, "substr": "a", "replace": "<a>b"}
        if subject == "\u0345" and pattern in ("[[:alpha:]]", "[[:lower:]]"):
            departures = {"like": False, "count": 0, "instr": 0, "substr": {"value": None},
                          "replace": subject}
        five(subject, pattern, "i" if operator.endswith("*") else "", departures=departures)
    return cases


def query(sql):
    return subprocess.run(["psql", "-X", "--no-password", "-A", "-t", "-q", "-v", "ON_ERROR_STOP=1"],
                          input=sql, text=True, check=True, stdout=subprocess.PIPE).stdout.splitlines()


def record():
    metadata, = query("SELECT version() || ' | ' || current_setting('server_encoding') || ' | ' || "
                      "datcollate || ' | ' || datctype FROM pg_database WHERE datname=current_database()")
    if not metadata.startswith("PostgreSQL 16.15 ") or not metadata.endswith(" | UTF8 | C.UTF-8 | C.UTF-8"):
        raise ValueError("The corpus requires PostgreSQL 16.15 with UTF8 and C.UTF-8")
    cases = corpus()
    results = query(";\n".join("SELECT COALESCE(to_json(v)::text, 'null') FROM (" + sql + " AS v) q"
                              for sql in cases) + ";")
    lines = ["# " + metadata, "# SQL, PostgreSQL value, optional Cohesion value or diagnostic (tab-separated JSON)"]
    for (sql, departure), result in zip(cases.items(), results, strict=True):
        fields = [sql, json.loads(result)]
        if departure is not None:
            if isinstance(departure, dict) and "value" in departure:
                departure = departure["value"]
            if departure == fields[1]:
                raise ValueError("Redundant departure: " + sql)
            fields.append(departure)
        lines.append("\t".join(json.dumps(field, ensure_ascii=False) for field in fields))
    Path(__file__).with_name("RegexFunctionsPostgres16_15.tsv").write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    record()
