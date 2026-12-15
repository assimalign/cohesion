-- PostgreSQL 16.15. Capture with psql -XqAt -v ON_ERROR_STOP=1 -F '<tab>' -f FullTextPostgres16.sql
-- Each row is executable SQL followed by text, NULL or !SQLSTATE.
BEGIN;
CREATE SCHEMA fulltext_oracle;
SET LOCAL search_path = fulltext_oracle, pg_catalog;
CREATE FUNCTION answer(expression text) RETURNS text LANGUAGE plpgsql AS $$
DECLARE value text;
BEGIN
  EXECUTE 'SELECT (' || expression || ')::text' INTO value;
  RETURN coalesce(value, 'NULL');
EXCEPTION WHEN OTHERS THEN RETURN '!' || SQLSTATE;
END
$$;

WITH configs(prefix) AS (VALUES (''), ('''simple'', '), ('''english'', ')),
documents(body) AS (VALUES ('The fox and a cat'), ('red red BLUE'), ('Dogs running jumped'),
  ('a an the'), ('café CAFÉ naïve'), ('123 456'), ('one, two!'), (''),
  ('fox the quick cat'), ('quiet fox'), ('cat cat cat'), ('Birds flying'), ('東京'), (NULL)),
constructors(name) AS (VALUES ('to_tsvector'), ('plainto_tsquery'), ('phraseto_tsquery'), ('websearch_to_tsquery')),
operators(body) AS (VALUES ('fox & cat'), ('fox | dog & !bird'), ('running:*'), ('cat:BA*'),
  ('!dog'), ('!!fox'), ('(fox | cat) <2> dog'), ('fox <-> the <-> cat'),
  ('fox <0> fox'), ('''red fox'''), ('''fox'' <-> ''cat'''), ('the & an'), ('fox:D'),
  (''), (NULL), ('fox &'), ('foo bar'), ('(dog'), ('dog <16385> cat')),
web(body) AS (VALUES ('"red fox" -dog'), ('fox OR cat'), ('"red the cat" or dog'),
  ('fox -dog -bird'), ('"fox'), ('cat & ()'), ('fox OR "running dogs"'), ('-dog'), ('the or a')),
vectors(v) AS (VALUES ('cat:1,2,5 dog:3 fox:8'), ('cat:1A dog:2B,4C fox:3D'), ('cat dog'), ('cat:4 fox:2'),
  ('Cat:1'), ('fox:1,3,5 dog:2,4'), (''), (NULL)),
queries(q) AS (VALUES ('cat'), ('cat & dog'), ('fox | dog'), ('!cat'), ('cat <-> dog'),
  ('dog <2> fox'), ('ca:*'), ('cat:A'), ('cat:DC'), ('!fox & cat'), (''), (NULL)),
ranks(name) AS (VALUES ('ts_rank'), ('ts_rank_cd')),
weights(w) AS (VALUES (''), ('ARRAY[0.2,0.3,0.6,0.8]::real[], '), ('ARRAY[-1,0,1,0.5]::real[], ')),
normalizations(n) AS (VALUES (''), (',0'), (',1'), (',2'), (',4'), (',8'), (',16'), (',32'), (',63'), (',-1')),
cases(expression) AS (
  SELECT format('%s(%s%L)', name, prefix, body) FROM constructors, configs, documents
  UNION ALL SELECT format('to_tsquery(%s%L)', prefix, body) FROM configs, operators
  UNION ALL SELECT format('websearch_to_tsquery(%s%L)', prefix, body) FROM configs, web
  UNION ALL SELECT format('%L::tsvector', v) FROM vectors
  UNION ALL SELECT format('%L::tsquery', q) FROM queries
  UNION ALL SELECT format('%L::tsvector @@ %L::tsquery', v,q) FROM vectors, queries
  UNION ALL SELECT format('%L::tsquery @@ %L::tsvector', q,v) FROM vectors, queries
  UNION ALL SELECT format('%s(%s%L::tsvector,%L::tsquery%s)', name,w,v,q,n)
    FROM ranks, weights, vectors, queries, normalizations
    WHERE v IN ('cat:1A dog:2B,4C fox:3D','cat:1,2,5 dog:3 fox:8') AND q IN ('cat','cat & dog','dog <2> fox','ca:*')
  UNION ALL SELECT format('%L::tsquery %s %L::tsquery', q,op,'fox')
    FROM queries, (VALUES ('&&'), ('||'), ('<->')) AS t(op)
  UNION ALL SELECT format('!!%L::tsquery', q) FROM queries
  UNION ALL SELECT format('%s(%s,''cat:1''::tsvector,''cat''::tsquery)',name,scale)
    FROM ranks, (VALUES ('ARRAY[1,2]::real[]'), ('ARRAY[0,1,2,0]::real[]'), ('ARRAY[0,NULL,1,0]::real[]'),
                        ('ARRAY[0,1,1,0,NULL]::real[]'), ('NULL::real[]')) AS t(scale)
  UNION ALL SELECT format('%L::tsvector', positions) FROM (VALUES
      ('t:1ddc'), ('t:1d*'), ('t:1AA'), ('t:1ab'), ('x:1 x:16383,16383A'),
      ('x:16383A,16383B,1,2,3,4,5'), ('a:1A,2B,3C,4D,16382,16383,16384A,20000B'),
      ('x:' || (SELECT string_agg(i::text,',' ORDER BY i) FROM generate_series(1,255) i) || ' x:256B,256A')
    ) AS boundary(positions)
  UNION ALL SELECT format('%s(NULL::tsvector,''cat''::tsquery)',name) FROM ranks
  UNION ALL SELECT format('%s(''cat:1''::tsvector,NULL::tsquery)',name) FROM ranks
  UNION ALL SELECT format('%s(''missing'',''fox'')',name) FROM constructors
  UNION ALL SELECT format('%s(''cat'')',name) FROM (VALUES ('to_tsvector'), ('to_tsquery')) AS names(name)
  UNION ALL VALUES ($q$'a:0'::tsvector$q$), ($q$'a:3X'::tsvector$q$), ($q$'a:1,'::tsvector$q$),
    ($q$'a:1* b:13d a:2A c:3c'::tsvector$q$), ($q$'z:2,1 a z:2A'::tsvector$q$),
    ($q$tsvector '''a b'':2A ''you''''re'':3'$q$), ($q$tsquery '''a b'' & ''you''''re'''$q$),
    ($q$cast('foo:2C bar:4' as tsvector)$q$), ($q$cast('fox | cat' as tsquery)$q$),
    ($q$'foo &'::tsquery$q$), ($q$'fox <16385> dog'::tsquery$q$), ($q$to_tsquery('missing','cat')$q$),
    ($q$'cats'::text @@ to_tsquery('cat')$q$), ($q$to_tsvector('cats') @@ 'cat'$q$),
    ($q$ts_rank('{0.1,0.2,0.4,1}',tsvector 'x:1',tsquery 'x')$q$)
)
SELECT DISTINCT 'SELECT ' || expression, answer(expression) FROM cases ORDER BY 1;
DROP SCHEMA fulltext_oracle CASCADE;
COMMIT;
