"""Record Boolean match and exponentiation results from PostgreSQL 16.15."""

import json
import random
import subprocess
from pathlib import Path


def literal(value):
    return "NULL::TEXT" if value is None else "'" + value.replace("'", "''") + "'"


def corpus():
    rng = random.Random(1797)
    subjects = [None, "", "a", "ab", "aa", "abc", "A", "9", "_", ".", "%",
                "É", "e\u0301", "ß", "😀", "𐐨", "٣", "a\nb", "a\n", "\n", "雪", "'"]
    patterns = ["", "a|ab", "ab|a", "^(a|ab)$", "^(ab|a)$", ".", "^.$", "^..$",
                "a$", "^b", "a.b", "^[😀𐐀-𐐨]$", "^[^😀]$", "^(?:a|b){0,3}?$",
                "(?i)^é$", "***:a", "(?n)^b", "(?n)a.b", "(?p)a.b", "(?w)^b",
                r"\A[a-z]+\Z", r"\ma\M", r"\yab\y", r"a\Yb", None]
    cases = []
    for operator in ("~", "~*", "!~", "!~*"):
        for i, pattern in enumerate(patterns):
            for subject in [subjects[i % len(subjects)], rng.choice(subjects)]:
                cases.append(("boolean", f"SELECT {literal(subject)} {operator} {literal(pattern)}"))
        for _ in range(32):
            atom = rng.choice(["a", "é", "[0-9]", "(?:ab|b)", "[[:alpha:]]", ".", "😀"])
            quant = rng.choice(["", "?", "*", "+?", "{1,3}", "{2}"])
            pattern = rng.choice(["", "^"]) + atom + quant + rng.choice(["", "$", "|ab"])
            cases.append(("boolean", f"SELECT {literal(rng.choice(subjects))} {operator} {literal(pattern)}"))
    for subject, pattern in [
        ("ab", "a|ab"), ("ab", "ab|a"), ("ab", "^(a|ab)$"), ("ab", "^(ab|a)$"),
        ("a\nb", "a.b"), ("a\n", "a$"), ("a\nb", "^b"), ("a\nb", "(?n)^b"),
        ("😀", "^.$"), ("😀", "^..$"), ("a😀b", "^a[^a]b$"), ("😀", "^[😀]$"),
        ("é", r"^\w$"), ("٣", r"^\d$"), ("٣", "[[:alpha:]]"), ("\u0301", r"^\w$"),
        ("ͅ", "[[:alpha:]]"), ("ͅ", "[[:lower:]]"), ("😀", "[[:punct:]]"), ("\u2009", r"\s"), ("𐐀", "[[:upper:]]"),
        ("ab c", r"\mab\M"), ("!ab!", r"\yab\y"), ("ab", r"a\Yb"),
    ]:
        cases.append(("boolean", f"SELECT {literal(subject)} ~ {literal(pattern)}"))
    for subject, pattern in [("É", "é"), ("Σ", "σ"), ("ς", "σ"), ("ſ", "s"),
                             ("İ", "i"), ("ı", "I"), ("K", "k"), ("𐐀", "𐐨")]:
        cases.append(("boolean", f"SELECT {literal(subject)} ~* {literal(pattern)}"))
    for operator in ["SIMILAR TO", "NOT SIMILAR TO"]:
        for subject, pattern, escape in [
            ("a%b", "a!%b", "!"), ("a_b", "a😀_b", "😀"), ("a%b", r"a\%b", "default"),
            ("abc", "a%c", ""), ("a\nb", "a_b", "default"), ("abc", "b", "default"),
            ("_", "[%_]", "!"), ("]", "[]%]", ""), (".", ".", "default"), ("x", ".", ""),
            ("éx", "[é]_", "😀"), ("é_", "[é]_", "😀"), ("éx", "[😀é]_", "😀"),
            ("5", "[[:digit:]]", "!"), ("!", "[!%]", "!"), ("a", "a!", "!"),
            ("aaab", 'a%!"b!"', "!"), ("ab", "(a|aa)b", ""), ("😀", "_", ""),
            (None, "%", ""), ("", None, "!"), ("x", "_", None),
        ]:
            suffix = "" if escape == "default" else " ESCAPE " + literal(escape)
            cases.append(("boolean", f"SELECT {literal(subject)} {operator} {literal(pattern)}{suffix}"))
        for _ in range(32):
            pattern = rng.choice(["%", "_", "a", "[[:digit:]]", "😀", "(ab|b)"]) + rng.choice(["", "%", "_"])
            suffix = rng.choice(["", " ESCAPE ''", " ESCAPE '!'", " ESCAPE '😀'"])
            cases.append(("boolean", f"SELECT {literal(rng.choice(subjects))} {operator} {literal(pattern)}{suffix}"))
    for expression in ["-2 ^ 2", "2 ^ 3 ^ 2", "2 ^ -1", "2 * 3 ^ 2", "12 / 2 ^ 2",
                       "10 % 2::NUMERIC ^ 3::NUMERIC", "(-3)::INT ^ 3::INT", "1.5::NUMERIC ^ 2",
                       "4::NUMERIC ^ 0.5::NUMERIC", "2::DOUBLE PRECISION ^ -3",
                       "NULL::INT ^ 2", "2 ^ NULL::INT"]:
        cases.append(("power", "SELECT " + expression))
    return list(dict.fromkeys(cases))


def record():
    cli = ["psql", "-X", "--no-password", "-h", "127.0.0.1", "-U", "oracle",
           "-d", "lateral_oracle", "-A", "-t", "-q", "-v", "ON_ERROR_STOP=1", "-P", "null=NULL"]
    def query(sql):
        return subprocess.run(cli, input=sql, text=True, capture_output=True, check=True).stdout.splitlines()

    metadata, = query("SELECT version() || ' | ' || current_setting('server_encoding') || ' | ' || "
                      "datcollate || ' | ' || datctype FROM pg_database WHERE datname=current_database()")
    if not metadata.startswith("PostgreSQL 16.15 "):
        raise ValueError("Oracle version mismatch")
    cases = corpus()
    values = query(";\n".join("SELECT v, pg_typeof(v) FROM (" + sql + " AS v) AS q"
                              if kind == "power" else sql for kind, sql in cases) + ";")
    lines = ["# " + metadata, "# seed 1797", "# kind\tPostgreSQL result\tSQL (JSON string)\tCohesion departure (if any)"]
    for (kind, sql), value in zip(cases, values, strict=True):
        departure = ""
        if sql in ["SELECT 'ͅ' ~ '[[:alpha:]]'", "SELECT 'ͅ' ~ '[[:lower:]]'"]:
            departure = "\tf"  # Unicode category Mn versus libc alphabetic/lowercase.
        if kind == "power":
            # Compare the type of the entire projection (including surrounding arithmetic).
            approximate = {"SELECT 4::NUMERIC ^ 0.5::NUMERIC", "SELECT 2::DOUBLE PRECISION ^ -3"}
            actual_type = "double precision" if sql in approximate else "numeric"
            if actual_type != value.split("|")[1]:
                departure = "\t" + actual_type
        lines.append(f"{kind}\t{value}\t" + json.dumps(sql, ensure_ascii=False) + departure)
    Path(__file__).with_name("RegexPostgres16_15.tsv").write_text("\n".join(lines) + "\n", encoding="utf-8")


if __name__ == "__main__":
    record()
