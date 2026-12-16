-- PostgreSQL 16.15. Use psql -XqAt -v ON_ERROR_STOP=1 -F '<tab>' -f FullTextCollectionsPostgres16.sql
-- Columns hold SQL, PostgreSQL text or !SQLSTATE, and the Cohesion override (refusal or PostgreSQL label analysis).
BEGIN;
CREATE TEMP TABLE words (term text);
INSERT INTO words VALUES ('cat'), ('dog'), ('fox'), ('red'), ('blue'), ('bird'),
    ('stone'), ('cloud'), ('oak'), ('lake'), ('moon'), ('rain');
CREATE TYPE pg_temp.token_label AS ENUM ('cat','dog','fox','red','blue','bird','stone','cloud','oak','lake','moon','rain');
CREATE FUNCTION pg_temp.answer(expression text) RETURNS text LANGUAGE plpgsql AS $$
DECLARE value text;
BEGIN
  EXECUTE 'SELECT (' || expression || ')::text' INTO value;
  RETURN coalesce(value, 'NULL');
EXCEPTION WHEN OTHERS THEN RETURN '!' || SQLSTATE;
END
$$;

-- Seed the permutation independently of session state. Vary the third
-- operand between an existing term and one absent from the document.
WITH shuffled AS (
  SELECT term, row_number() OVER (ORDER BY md5('41693' || term) COLLATE "C") AS n FROM words
), inputs AS (
  SELECT a.term AS x, b.term AS y, CASE WHEN a.n % 2 = 0 THEN a.term ELSE c.term END AS z
  FROM shuffled a JOIN shuffled b ON b.n = 1 + a.n % 12 JOIN shuffled c ON c.n = 1 + (a.n + 1) % 12
), templates(pattern, refusal) AS (VALUES
  ($q$to_tsvector(array_to_string(ARRAY[%1$L,%2$L],' ')) @@ (to_tsquery(%3$L) && to_tsquery(%2$L))$q$, NULL),
  ($q$to_tsvector(array_to_string(ARRAY[%1$L,NULL,%2$L],' '))$q$, NULL),
  ($q$to_tsvector(%1$L) @@ (plainto_tsquery(%3$L) || !!to_tsquery(%2$L))$q$, NULL),
  ($q$to_tsvector(array_to_string(ARRAY[%1$L] || ARRAY[%2$L],' ')) @@ (to_tsquery(%3$L) <-> to_tsquery(%2$L))$q$, NULL),
  ($q$phraseto_tsquery(array_to_string(ARRAY[%1$L,%2$L],' ')) && to_tsquery(%3$L)$q$, NULL),
  ($q$websearch_to_tsquery(array_to_string(ARRAY[%1$L,'OR',%2$L],' ')) @@ to_tsvector(%3$L)$q$, NULL),
  ($q$ARRAY[%1$L,%2$L] && ARRAY[%3$L] AND to_tsvector(%1$L) @@ to_tsquery(%3$L)$q$, NULL),
  ($q$ARRAY[%1$L] @> ARRAY[%3$L] OR to_tsvector(%2$L) @@ !!to_tsquery(%1$L)$q$, NULL),
  ($q$to_tsvector(jsonb_build_object('body',%1$L) ->> 'body') @@ to_tsquery(%3$L)$q$, NULL),
  ($q$to_tsquery(%1$L) @@ to_tsvector(json_object('k' VALUE %3$L) ->> 'k')$q$, NULL),
  ($q$to_tsvector(json_array(%1$L,%2$L) ->> 0) @@ plainto_tsquery(%3$L)$q$, NULL),
  ($q$jsonb_build_array(%1$L,%2$L) @> to_jsonb(ARRAY[%3$L]) AND to_tsvector(%1$L) @@ to_tsquery(%3$L)$q$, NULL),
  ($q$jsonb_build_array(%3$L) <@ jsonb_build_array(%1$L,%2$L) OR to_tsvector(%1$L) @@ to_tsquery(%2$L)$q$, NULL),
  ($q$jsonb_build_object(%1$L, to_tsvector(%1$L) @@ to_tsquery(%3$L)) ? %3$L$q$, NULL),
  ($q$jsonb_build_array(%1$L,%2$L) ?& ARRAY[%3$L,%2$L] AND to_tsvector(%2$L) @@ to_tsquery(%2$L)$q$, NULL),
  ($q$jsonb_build_array(%1$L) ?| ARRAY[%3$L,%2$L] OR to_tsvector(%1$L) @@ to_tsquery(%2$L)$q$, NULL),
  ($q$to_tsvector(%1$L::token_label::text) @@ to_tsquery(%3$L::token_label::text)$q$, NULL),
  ($q$to_tsvector(array_to_string(ARRAY[%1$L::token_label::text,%2$L],' ')) @@ (to_tsquery(%3$L) && !!to_tsquery(%2$L))$q$, NULL),
  ($q$ts_rank(ARRAY[0.1,0.2,0.4,1]::real[],to_tsvector(%1$L),to_tsquery(%3$L)) > 0$q$, NULL),
  ($q$ts_rank_cd(to_tsvector(%1$L),to_tsquery(%3$L) || to_tsquery(%2$L)) > 0$q$, NULL),
  ($q$to_tsvector(ARRAY[%1$L,%2$L])$q$, NULL),
  ($q$to_tsquery(ARRAY[%1$L])$q$, NULL),
  ($q$to_tsvector(%1$L::token_label%4$s)$q$, NULL),
  ($q$plainto_tsquery(%1$L::token_label%4$s)$q$, NULL),
  ($q$to_tsquery(%1$L) && ARRAY[%2$L]$q$, NULL),
  ($q$ARRAY[%1$L] && to_tsquery(%2$L)$q$, NULL),
  ($q$to_tsquery(%1$L) || ARRAY[%2$L]$q$, NULL),
  ($q$to_tsvector(json_object('k' VALUE %1$L))$q$, '!CS01006'),
  ($q$to_tsvector(jsonb_build_array(%1$L,%2$L))$q$, '!CS01006'),
  ($q$array_agg(to_tsvector(%1$L))$q$, '!CS05100'),
  ($q$ARRAY[to_tsquery(%1$L) && to_tsquery(%2$L)]$q$, '!CS05100'),
  ($q$json_array(to_tsvector(%1$L))$q$, '!CS05100'),
  ($q$json_object('q' VALUE to_tsquery(%1$L))$q$, '!CS05100'),
  ($q$jsonb_build_array(to_tsquery(%1$L) <-> to_tsquery(%2$L))$q$, '!CS05100'),
  ($q$jsonb_build_object('v',to_tsvector(%1$L))$q$, '!CS05100'),
  ($q$to_jsonb(!!to_tsquery(%1$L))$q$, '!CS05100')
), cases AS (
  SELECT format(pattern,x,y,z,'') AS expression, format(pattern,x,y,z,'::text') AS with_cast, refusal
  FROM inputs CROSS JOIN templates
)
SELECT 'SELECT ' || expression, pg_temp.answer(expression),
       CASE WHEN with_cast <> expression THEN pg_temp.answer(with_cast) ELSE coalesce(refusal, '-') END
FROM cases ORDER BY expression COLLATE "C";
ROLLBACK;
