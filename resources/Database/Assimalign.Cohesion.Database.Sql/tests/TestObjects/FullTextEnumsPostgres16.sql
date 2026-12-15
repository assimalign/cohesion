-- PostgreSQL 16.15. Use psql -XqAt -v ON_ERROR_STOP=1 -F '<tab>' -f FullTextEnumsPostgres16.sql
-- Columns hold the raw SQL, PostgreSQL answer with the enum cast to text, and any Cohesion refusal.
BEGIN;
CREATE TYPE pg_temp.token_label AS ENUM ('Cats','Running','english','simple');
CREATE DOMAIN pg_temp.token_domain AS token_label;
CREATE TEMP TABLE words(id int, term token_label, label token_domain);
INSERT INTO words VALUES (1,'Cats','Running'), (2,'Running','Cats'), (3,'english','simple');
CREATE FUNCTION pg_temp.answer(statement text) RETURNS text LANGUAGE plpgsql AS $$
DECLARE value text;
BEGIN
  EXECUTE statement INTO value;
  RETURN coalesce(value, 'NULL');
EXCEPTION WHEN OTHERS THEN RETURN '!' || SQLSTATE;
END
$$;

-- Each %s marks exactly one argument. Keep the other arguments valid for that signature.
WITH constructors(name) AS (VALUES
  ('to_tsvector'), ('to_tsquery'), ('plainto_tsquery'), ('phraseto_tsquery'), ('websearch_to_tsquery')
), inputs(pattern, refusal) AS (VALUES
  ('(%s)', NULL), ('(''english'',%s)', NULL), ('(%s,''Cats'')', '!CS05102')
), ranks(name) AS (VALUES ('ts_rank'), ('ts_rank_cd')),
rank_inputs(args) AS (VALUES
  (ARRAY['tsvector ''cat:1''','tsquery ''cat''']),
  (ARRAY['tsvector ''cat:1''','tsquery ''cat''','1']),
  (ARRAY['ARRAY[0.1,0.2,0.4,1]::real[]','tsvector ''cat:1''','tsquery ''cat''']),
  (ARRAY['ARRAY[0.1,0.2,0.4,1]::real[]','tsvector ''cat:1''','tsquery ''cat''','1'])
), operators(pattern, refusal) AS (VALUES
  ($q$%s @@ tsquery 'cat'$q$, NULL),
  ($q$tsquery 'cat' @@ %s$q$, '!CS01006'),
  ($q$%s @@ tsvector 'cat:1'$q$, '!CS01006'),
  ($q$tsvector 'cat:1' @@ %s$q$, '!CS01006'),
  ($q$'Cats'::text @@ %s$q$, '!CS01006'),
  ($q$%s && tsquery 'cat'$q$, '!CS01006'),
  ($q$tsquery 'cat' && %s$q$, '!CS01006'),
  ($q$%s || tsquery 'cat'$q$, '!CS01006'),
  ($q$tsquery 'cat' || %s$q$, '!CS01006'),
  ($q$%s <-> tsquery 'cat'$q$, '!CS01006'),
  ($q$tsquery 'cat' <-> %s$q$, '!CS01006'),
  ($q$!!(%s)$q$, '!CS01006')
), positions(pattern, refusal) AS (
  SELECT name || pattern, refusal FROM constructors CROSS JOIN inputs
  UNION ALL
  SELECT name || '(' || array_to_string(args[1:i-1] || ARRAY['%s'] || args[i+1:], ',') || ')', '!CS01006'
  FROM ranks CROSS JOIN rank_inputs CROSS JOIN LATERAL generate_subscripts(args, 1) AS pos(i)
  UNION ALL
  SELECT * FROM operators
), seeded AS (
  -- Choose a row deterministically. Even a valid configuration label must fail in a constant-only position.
  SELECT pattern, refusal, w.* FROM positions
  CROSS JOIN LATERAL (
    SELECT * FROM words WHERE id = CASE WHEN refusal = '!CS05102' THEN 3
      ELSE 1 + (get_byte(decode(md5('73481' || pattern), 'hex'), 0) % 2) END
  ) AS w
), cases AS (
  SELECT 'SELECT ' || format(pattern, arg) || ' FROM words WHERE id = ' || id AS raw_sql,
         'SELECT (' || format(pattern, '(' || arg || ')::text') || ')::text FROM words WHERE id = ' || id AS cast_sql,
         refusal
  FROM seeded CROSS JOIN LATERAL (VALUES
    ('term'), (format('%L::token_label', term)), ('COALESCE(NULL::token_label,term)'), ('label'), ('NULL::token_label')
  ) AS forms(arg)
)
SELECT raw_sql, pg_temp.answer(cast_sql), coalesce(refusal, '-') FROM cases ORDER BY raw_sql COLLATE "C";
ROLLBACK;
