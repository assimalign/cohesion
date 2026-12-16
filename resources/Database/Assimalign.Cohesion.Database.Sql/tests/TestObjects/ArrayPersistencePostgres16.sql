-- PostgreSQL REL_16_15. Replay with psql -X -qAt -F '<tab>' -v ON_ERROR_STOP=1 -f this-file.
-- Each key has UTF-8 hex, NULL or !SQLSTATE. Successful commands return hex for ok.
-- The psql output pipes use Python 3 to encode unmodified COPY bytes, including the final LF.
BEGIN;
CREATE SCHEMA array_persistence_oracle;
SET LOCAL search_path = array_persistence_oracle, pg_catalog;
SET LOCAL standard_conforming_strings = on;
SET LOCAL timezone = 'UTC';
SET LOCAL datestyle = 'ISO, MDY';
SET LOCAL intervalstyle = 'postgres';
SET LOCAL bytea_output = 'hex';
CREATE DOMAIN tinyint AS smallint CHECK (VALUE BETWEEN -128 AND 127);

CREATE FUNCTION observe(statement text) RETURNS text LANGUAGE plpgsql AS $$
DECLARE result text;
BEGIN
    IF left(statement,7) = 'SELECT ' THEN
        EXECUTE statement INTO STRICT result;
    ELSE
        EXECUTE statement;
        result := 'ok';
    END IF;
    RETURN coalesce(encode(convert_to(result,'UTF8'),'hex'), 'NULL');
EXCEPTION WHEN OTHERS THEN
    RETURN '!' || SQLSTATE;
END $$;

SELECT 'create-guarded', observe($q$CREATE TABLE guarded(id INT PRIMARY KEY, a INT[] DEFAULT ARRAY[1,NULL,3] CHECK (cardinality(a)<=4), b INT[] GENERATED ALWAYS AS (a[:2] || 7) STORED, n INT GENERATED ALWAYS AS (cardinality(a)) STORED, CHECK (a IS NULL OR NOT (a && ARRAY[99])))$q$);
SELECT 'create-tail', observe($q$CREATE FUNCTION tail_of(a INT[]) RETURNS INT[] LANGUAGE SQL IMMUTABLE RETURN a[2:]$q$);
SELECT 'create-rank', observe($q$CREATE FUNCTION sorted_values(a INT[]) RETURNS INT[] LANGUAGE SQL STABLE RETURN ARRAY(SELECT x FROM unnest(a) u(x) ORDER BY x NULLS LAST)$q$);
SELECT 'create-guard-view', observe($q$CREATE VIEW guard_view AS SELECT id,a,b,n,tail_of(a) AS tail,sorted_values(a) AS ranked FROM guarded$q$);
SELECT 'create-flat', observe($q$CREATE VIEW flat AS SELECT id,x,k FROM guarded, unnest(a) WITH ORDINALITY u(x,k)$q$);
SELECT 'create-restored', observe($q$CREATE VIEW restored AS SELECT id,array_agg(x ORDER BY k) AS a FROM flat GROUP BY id$q$);
SELECT 'create-collected', observe($q$CREATE VIEW collected AS SELECT id,ARRAY(SELECT x FROM unnest(a) u(x) ORDER BY x NULLS LAST) AS ranked FROM guarded$q$);
SELECT 'insert-1', observe($q$INSERT INTO guarded(id,a) VALUES(1,DEFAULT)$q$);
SELECT 'view-1-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=1$q$);
SELECT 'view-1-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=1$q$);
SELECT 'view-1-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=1$q$);
SELECT 'view-1-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=1$q$);
SELECT 'view-1-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=1$q$);
SELECT 'collected-1', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=1$q$);
SELECT 'restored-1', observe($q$SELECT (a)::TEXT FROM restored WHERE id=1$q$);
SELECT 'insert-2', observe($q$INSERT INTO guarded(id,a) VALUES(2,NULL)$q$);
SELECT 'view-2-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=2$q$);
SELECT 'view-2-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=2$q$);
SELECT 'view-2-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=2$q$);
SELECT 'view-2-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=2$q$);
SELECT 'view-2-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=2$q$);
SELECT 'collected-2', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=2$q$);
SELECT 'insert-3', observe($q$INSERT INTO guarded(id,a) VALUES(3,ARRAY[]::INT[])$q$);
SELECT 'view-3-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=3$q$);
SELECT 'view-3-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=3$q$);
SELECT 'view-3-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=3$q$);
SELECT 'view-3-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=3$q$);
SELECT 'view-3-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=3$q$);
SELECT 'collected-3', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=3$q$);
SELECT 'insert-4', observe($q$INSERT INTO guarded(id,a) VALUES(4,ARRAY[NULL]::INT[])$q$);
SELECT 'view-4-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=4$q$);
SELECT 'view-4-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=4$q$);
SELECT 'view-4-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=4$q$);
SELECT 'view-4-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=4$q$);
SELECT 'view-4-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=4$q$);
SELECT 'collected-4', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=4$q$);
SELECT 'restored-4', observe($q$SELECT (a)::TEXT FROM restored WHERE id=4$q$);
SELECT 'insert-5', observe($q$INSERT INTO guarded(id,a) VALUES(5,ARRAY[1])$q$);
SELECT 'view-5-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=5$q$);
SELECT 'view-5-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=5$q$);
SELECT 'view-5-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=5$q$);
SELECT 'view-5-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=5$q$);
SELECT 'view-5-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=5$q$);
SELECT 'collected-5', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=5$q$);
SELECT 'restored-5', observe($q$SELECT (a)::TEXT FROM restored WHERE id=5$q$);
SELECT 'insert-6', observe($q$INSERT INTO guarded(id,a) VALUES(6,ARRAY[2,1,NULL])$q$);
SELECT 'view-6-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=6$q$);
SELECT 'view-6-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=6$q$);
SELECT 'view-6-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=6$q$);
SELECT 'view-6-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=6$q$);
SELECT 'view-6-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=6$q$);
SELECT 'collected-6', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=6$q$);
SELECT 'restored-6', observe($q$SELECT (a)::TEXT FROM restored WHERE id=6$q$);
SELECT 'insert-7', observe($q$INSERT INTO guarded(id,a) VALUES(7,ARRAY[4,NULL,2,1])$q$);
SELECT 'view-7-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=7$q$);
SELECT 'view-7-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=7$q$);
SELECT 'view-7-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=7$q$);
SELECT 'view-7-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=7$q$);
SELECT 'view-7-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=7$q$);
SELECT 'collected-7', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=7$q$);
SELECT 'restored-7', observe($q$SELECT (a)::TEXT FROM restored WHERE id=7$q$);
SELECT 'insert-8', observe($q$INSERT INTO guarded(id,a) VALUES(8,ARRAY[1,1,1,1])$q$);
SELECT 'view-8-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=8$q$);
SELECT 'view-8-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=8$q$);
SELECT 'view-8-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=8$q$);
SELECT 'view-8-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=8$q$);
SELECT 'view-8-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=8$q$);
SELECT 'collected-8', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=8$q$);
SELECT 'restored-8', observe($q$SELECT (a)::TEXT FROM restored WHERE id=8$q$);
SELECT 'insert-9', observe($q$INSERT INTO guarded(id,a) VALUES(9,ARRAY[NULL,1,NULL])$q$);
SELECT 'view-9-a', observe($q$SELECT (a)::TEXT FROM guard_view WHERE id=9$q$);
SELECT 'view-9-b', observe($q$SELECT (b)::TEXT FROM guard_view WHERE id=9$q$);
SELECT 'view-9-n', observe($q$SELECT (n)::TEXT FROM guard_view WHERE id=9$q$);
SELECT 'view-9-tail', observe($q$SELECT (tail)::TEXT FROM guard_view WHERE id=9$q$);
SELECT 'view-9-ranked', observe($q$SELECT (ranked)::TEXT FROM guard_view WHERE id=9$q$);
SELECT 'collected-9', observe($q$SELECT (ranked)::TEXT FROM collected WHERE id=9$q$);
SELECT 'restored-9', observe($q$SELECT (a)::TEXT FROM restored WHERE id=9$q$);
SELECT 'insert-10', observe($q$INSERT INTO guarded(id,a) VALUES(10,ARRAY[99])$q$);
SELECT 'insert-11', observe($q$INSERT INTO guarded(id,a) VALUES(11,ARRAY[1,2,3,4,5])$q$);
SELECT 'failed-update', observe($q$UPDATE guarded SET a=ARRAY[99] WHERE id=1$q$);
SELECT 'after-failed-update', observe($q$SELECT (a)::TEXT FROM guarded WHERE id=1$q$);
SELECT 'replace-default', observe($q$ALTER TABLE guarded ALTER a SET DEFAULT '{4,1}'$q$);
SELECT 'new-default', observe($q$INSERT INTO guarded(id) VALUES(15)$q$);
SELECT 'read-default', observe($q$SELECT (a)::TEXT FROM guarded WHERE id=15$q$);
SELECT 'read-generated', observe($q$SELECT (b)::TEXT FROM guarded WHERE id=15$q$);

-- Join the common column and element identifiers. The catalogs use different schema names.
SELECT 'column-guarded-1', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guarded' AND ordinal_position=1 AND table_schema='array_persistence_oracle'$q$);
SELECT 'column-guarded-2', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guarded' AND ordinal_position=2 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-guarded-2', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='guarded' AND c.ordinal_position=2 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-guarded-3', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guarded' AND ordinal_position=3 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-guarded-3', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='guarded' AND c.ordinal_position=3 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-guarded-4', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guarded' AND ordinal_position=4 AND table_schema='array_persistence_oracle'$q$);
SELECT 'column-guard_view-1', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guard_view' AND ordinal_position=1 AND table_schema='array_persistence_oracle'$q$);
SELECT 'column-guard_view-2', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guard_view' AND ordinal_position=2 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-guard_view-2', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='guard_view' AND c.ordinal_position=2 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-guard_view-3', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guard_view' AND ordinal_position=3 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-guard_view-3', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='guard_view' AND c.ordinal_position=3 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-guard_view-4', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guard_view' AND ordinal_position=4 AND table_schema='array_persistence_oracle'$q$);
SELECT 'column-guard_view-5', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guard_view' AND ordinal_position=5 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-guard_view-5', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='guard_view' AND c.ordinal_position=5 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-guard_view-6', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='guard_view' AND ordinal_position=6 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-guard_view-6', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='guard_view' AND c.ordinal_position=6 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-restored-1', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='restored' AND ordinal_position=1 AND table_schema='array_persistence_oracle'$q$);
SELECT 'column-restored-2', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='restored' AND ordinal_position=2 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-restored-2', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='restored' AND c.ordinal_position=2 AND c.table_schema='array_persistence_oracle'$q$);
SELECT 'column-collected-1', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='collected' AND ordinal_position=1 AND table_schema='array_persistence_oracle'$q$);
SELECT 'column-collected-2', observe($q$SELECT upper(data_type) || dtd_identifier FROM information_schema.columns WHERE table_name='collected' AND ordinal_position=2 AND table_schema='array_persistence_oracle'$q$);
SELECT 'element-collected-2', observe($q$SELECT upper(e.data_type) || e.dtd_identifier FROM information_schema.columns c JOIN information_schema.element_types e ON c.table_catalog=e.object_catalog AND c.table_schema=e.object_schema AND c.table_name=e.object_name AND c.dtd_identifier=e.collection_type_identifier WHERE c.table_name='collected' AND c.ordinal_position=2 AND c.table_schema='array_persistence_oracle'$q$);

-- Assignment, explicit input, element failure and the complete table after each step.
SELECT 'create-changes', observe($q$CREATE TABLE changes(id INT,v INT)$q$);
SELECT 'write-changes', observe($q$INSERT INTO changes VALUES(1,7),(2,70000),(3,NULL)$q$);
SELECT 'alter-scalar-auto', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT[]$q$);
SELECT 'alter-scalar-auto-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-scalar-auto-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-scalar-auto-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-scalar-using', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT[] USING ARRAY[v,NULL]$q$);
SELECT 'alter-scalar-using-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-scalar-using-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-scalar-using-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-widen', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE BIGINT[]$q$);
SELECT 'alter-widen-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-widen-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-widen-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-overflow', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE SMALLINT[]$q$);
SELECT 'alter-overflow-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-overflow-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-overflow-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-as-strings', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE TEXT[]$q$);
SELECT 'alter-as-strings-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-as-strings-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-as-strings-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-no-implicit-input', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT[]$q$);
SELECT 'alter-no-implicit-input-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-no-implicit-input-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-no-implicit-input-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-explicit-input', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT[] USING v::INT[]$q$);
SELECT 'alter-explicit-input-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-explicit-input-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-explicit-input-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-output', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE TEXT$q$);
SELECT 'alter-output-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-output-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-output-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-no-implicit-array', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT[]$q$);
SELECT 'alter-no-implicit-array-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-no-implicit-array-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-no-implicit-array-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-parse', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT[] USING v::INT[]$q$);
SELECT 'alter-parse-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-parse-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-parse-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'alter-extract', observe($q$ALTER TABLE changes ALTER COLUMN v TYPE INT USING v[1]$q$);
SELECT 'alter-extract-1', observe($q$SELECT (v)::TEXT FROM changes WHERE id=1$q$);
SELECT 'alter-extract-2', observe($q$SELECT (v)::TEXT FROM changes WHERE id=2$q$);
SELECT 'alter-extract-3', observe($q$SELECT (v)::TEXT FROM changes WHERE id=3$q$);
SELECT 'bad-input', observe($q$CREATE TABLE broken(id INT, v TEXT[])$q$);
SELECT 'bad-write', observe($q$INSERT INTO broken VALUES(1,'{1,NULL}'),(2,'{2,oops}')$q$);
SELECT 'bad-element', observe($q$ALTER TABLE broken ALTER v TYPE INT[] USING v::INT[]$q$);
SELECT 'bad-element-1', observe($q$SELECT (v)::TEXT FROM broken WHERE id=1$q$);
SELECT 'bad-element-2', observe($q$SELECT (v)::TEXT FROM broken WHERE id=2$q$);
SELECT 'reject-array-json', observe($q$SELECT ARRAY[1]::JSON$q$);
SELECT 'reject-array-jsonb', observe($q$SELECT ARRAY[1]::JSONB$q$);
SELECT 'reject-json-array', observe($q$SELECT '[1]'::JSON::INT[]$q$);
SELECT 'reject-jsonb-array', observe($q$SELECT '[1]'::JSONB::INT[]$q$);
SELECT 'reject-scalar-json', observe($q$SELECT array_to_json(1)$q$);
SELECT 'reject-check-query', observe($q$CREATE TABLE bad_c(a INT[] CHECK (a=ARRAY(SELECT 1)))$q$);
SELECT 'reject-default-query', observe($q$CREATE TABLE bad_d(a INT[] DEFAULT ARRAY(SELECT 1))$q$);
SELECT 'reject-generated-query', observe($q$CREATE TABLE bad_g(i INT,a INT[] GENERATED ALWAYS AS (ARRAY(SELECT 1)) STORED)$q$);
SELECT 'reject-generated-volatile', observe($q$CREATE TABLE bad_v(i INT,a TIMESTAMPTZ[] GENERATED ALWAYS AS (ARRAY[CURRENT_TIMESTAMP]) STORED)$q$);

-- Scalar placement and assignment boundaries.
SELECT 'reject-agg-default', observe($q$CREATE TABLE ta(a INT[] DEFAULT array_agg(1))$q$);
SELECT 'reject-agg-check', observe($q$CREATE TABLE tb(a INT[] CHECK (cardinality(array_agg(1))>0))$q$);
SELECT 'reject-agg-generated', observe($q$CREATE TABLE tc(a INT[],g INT[] GENERATED ALWAYS AS (array_agg(1)) STORED)$q$);
SELECT 'reject-unnest-default', observe($q$CREATE TABLE td(a INT[] DEFAULT unnest(ARRAY[1]))$q$);
SELECT 'reject-unnest-check', observe($q$CREATE TABLE te(a INT[] CHECK (unnest(a)>0))$q$);
SELECT 'reject-unnest-generated', observe($q$CREATE TABLE tf(a INT[],g INT GENERATED ALWAYS AS (unnest(a)) STORED)$q$);
SELECT 'reject-virtual', observe($q$CREATE TABLE tg(a INT[],g INT GENERATED ALWAYS AS (a[1]) VIRTUAL)$q$);
SELECT 'round-create', observe($q$CREATE TABLE rounded(a NUMERIC[], b BOOLEAN[])$q$);
SELECT 'round-write', observe($q$INSERT INTO rounded VALUES('{1.5,-2.5,NULL}','{t,NULL,f}')$q$);
SELECT 'round-alter', observe($q$ALTER TABLE rounded ALTER a TYPE INT[]$q$);
SELECT 'round-boolean', observe($q$ALTER TABLE rounded ALTER b TYPE TEXT[]$q$);
SELECT 'round-read', observe($q$SELECT a::TEXT FROM rounded$q$);
SELECT 'bool-read', observe($q$SELECT b::TEXT FROM rounded$q$);
SELECT 'default-create', observe($q$CREATE TABLE inherited(a INT DEFAULT 7)$q$);
SELECT 'default-independent', observe($q$ALTER TABLE inherited ALTER a TYPE INT[] USING ARRAY[a]$q$);
SELECT 'default-insert', observe($q$INSERT INTO inherited VALUES(DEFAULT)$q$);
SELECT 'default-read', observe($q$SELECT a::TEXT FROM inherited$q$);
SELECT 'empty-create', observe($q$CREATE TABLE no_rows(a TEXT[])$q$);
SELECT 'empty-mismatch', observe($q$ALTER TABLE no_rows ALTER a TYPE UUID[]$q$);
SELECT 'empty-explicit', observe($q$ALTER TABLE no_rows ALTER a TYPE UUID[] USING a::UUID[]$q$);
SELECT 'incompatible-elements', observe($q$ALTER TABLE no_rows ALTER a TYPE DATE[] USING a::DATE[]$q$);
SELECT 'json-unknown', observe($q$SELECT to_json(5)::TEXT$q$);
SELECT 'json-array-null', observe($q$SELECT array_to_json(NULL::INT[])::TEXT$q$);
SELECT 'jsonb-array-empty', observe($q$SELECT to_jsonb(ARRAY[]::INT[])::TEXT$q$);

SELECT 'pair-table', observe($q$CREATE TABLE pairs(a BOOLEAN[],b INTEGER[],j JSON[],jb JSONB[])$q$);
SELECT 'pair-insert', observe($q$INSERT INTO pairs VALUES('{t,f,NULL}','{0,2,-1,NULL}','{1,2,NULL}','{1,2,NULL}')$q$);
SELECT 'bool-to-int-needs-using', observe($q$ALTER TABLE pairs ALTER a TYPE INTEGER[]$q$);
SELECT 'bool-to-int-explicit', observe($q$ALTER TABLE pairs ALTER a TYPE INTEGER[] USING a::INTEGER[]$q$);
SELECT 'bool-to-int-read', observe($q$SELECT a::TEXT FROM pairs$q$);
SELECT 'int-to-bool-needs-using', observe($q$ALTER TABLE pairs ALTER b TYPE BOOLEAN[]$q$);
SELECT 'int-to-bool-explicit', observe($q$ALTER TABLE pairs ALTER b TYPE BOOLEAN[] USING b::BOOLEAN[]$q$);
SELECT 'int-to-bool-read', observe($q$SELECT b::TEXT FROM pairs$q$);
SELECT 'json-element-rejected', observe($q$ALTER TABLE pairs ALTER j TYPE INTEGER[] USING j::INTEGER[]$q$);
SELECT 'json-element-read', observe($q$SELECT j::TEXT FROM pairs$q$);
SELECT 'jsonb-element-explicit', observe($q$ALTER TABLE pairs ALTER jb TYPE INTEGER[] USING jb::INTEGER[]$q$);
SELECT 'jsonb-element-read', observe($q$SELECT jb::TEXT FROM pairs$q$);
SELECT 'constructor-bool-int', observe($q$SELECT ARRAY[TRUE,FALSE,NULL]::INTEGER[]::TEXT$q$);
SELECT 'constructor-int-bool', observe($q$SELECT ARRAY[0,1,2,NULL]::BOOLEAN[]::TEXT$q$);
SELECT 'constructor-round', observe($q$SELECT ARRAY[1.5,-2.5,NULL]::INTEGER[]::TEXT$q$);
SELECT 'constructor-json', observe($q$SELECT ARRAY['1'::JSON]::INTEGER[]::TEXT$q$);
SELECT 'guarded-check-null', observe($q$SELECT array_to_json(a)::TEXT FROM guarded WHERE id=2$q$);
SELECT 'function-empty-array', observe($q$SELECT sorted_values(ARRAY[]::INT[])::TEXT$q$);
SELECT 'array-compact', observe($q$SELECT array_to_json(ARRAY[1,2,NULL])::TEXT$q$);

SELECT 'func-coerce', observe($q$CREATE FUNCTION flags(a BOOLEAN[]) RETURNS TEXT[] LANGUAGE SQL IMMUTABLE RETURN a$q$);
SELECT 'func-coerce-read', observe($q$SELECT flags(ARRAY[TRUE,FALSE,NULL])::TEXT$q$);
SELECT 'func-format', observe($q$CREATE FUNCTION format_array(a INTEGER[]) RETURNS TEXT LANGUAGE SQL IMMUTABLE RETURN a$q$);
SELECT 'func-format-read', observe($q$SELECT format_array(ARRAY[1,NULL])$q$);
SELECT 'func-rounded', observe($q$CREATE FUNCTION rounded_values(a NUMERIC[]) RETURNS INTEGER[] LANGUAGE SQL STABLE RETURN (SELECT a)$q$);
SELECT 'func-rounded-read', observe($q$SELECT rounded_values(ARRAY[1.5,-2.5,NULL])::TEXT$q$);
SELECT 'func-invalid', observe($q$CREATE FUNCTION wrong(a TEXT[]) RETURNS INTEGER[] LANGUAGE SQL IMMUTABLE RETURN a$q$);
SELECT 'func-invalid-query', observe($q$CREATE FUNCTION wrong_q(a TEXT[]) RETURNS INTEGER[] LANGUAGE SQL STABLE RETURN (SELECT a)$q$);

-- Read every conversion from storage and export each column through both COPY encoders.
SELECT 'boolean-table', observe($q$CREATE TABLE values_boolean(id INT,a boolean[])$q$);
SELECT 'boolean-store', observe($q$INSERT INTO values_boolean VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"true"}'),(4,'{"false",NULL}'),(5,'{NULL,"true","false"}'),(6,'{"true","true","false",NULL}'),(7,'{"false","true","false"}')$q$);
SELECT 'boolean-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=0$q$);
SELECT 'boolean-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=1$q$);
SELECT 'boolean-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=2$q$);
SELECT 'boolean-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=3$q$);
SELECT 'boolean-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=4$q$);
SELECT 'boolean-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=5$q$);
SELECT 'boolean-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=6$q$);
SELECT 'boolean-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_boolean WHERE id=7$q$);
SELECT 'boolean-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=0$q$);
SELECT 'boolean-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=1$q$);
SELECT 'boolean-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=2$q$);
SELECT 'boolean-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=3$q$);
SELECT 'boolean-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=4$q$);
SELECT 'boolean-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=5$q$);
SELECT 'boolean-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=6$q$);
SELECT 'boolean-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_boolean WHERE id=7$q$);
SELECT 'boolean-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=0$q$);
SELECT 'boolean-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=1$q$);
SELECT 'boolean-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=2$q$);
SELECT 'boolean-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=3$q$);
SELECT 'boolean-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=4$q$);
SELECT 'boolean-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=5$q$);
SELECT 'boolean-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=6$q$);
SELECT 'boolean-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_boolean WHERE id=7$q$);
-- copy copy-boolean-text
\o |python3 -c "import sys;print('copy-boolean-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_boolean(a) TO STDOUT (FORMAT text);
\o
-- copy copy-boolean-csv
\o |python3 -c "import sys;print('copy-boolean-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_boolean(a) TO STDOUT (FORMAT csv);
\o

SELECT 'tinyint-table', observe($q$CREATE TABLE values_tinyint(id INT,a tinyint[])$q$);
SELECT 'tinyint-store', observe($q$INSERT INTO values_tinyint VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"-128"}'),(4,'{"127",NULL}'),(5,'{NULL,"-128","127"}'),(6,'{"-128","-128","127",NULL}'),(7,'{"127","-128","127"}')$q$);
SELECT 'tinyint-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=0$q$);
SELECT 'tinyint-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=1$q$);
SELECT 'tinyint-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=2$q$);
SELECT 'tinyint-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=3$q$);
SELECT 'tinyint-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=4$q$);
SELECT 'tinyint-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=5$q$);
SELECT 'tinyint-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=6$q$);
SELECT 'tinyint-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_tinyint WHERE id=7$q$);
SELECT 'tinyint-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=0$q$);
SELECT 'tinyint-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=1$q$);
SELECT 'tinyint-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=2$q$);
SELECT 'tinyint-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=3$q$);
SELECT 'tinyint-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=4$q$);
SELECT 'tinyint-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=5$q$);
SELECT 'tinyint-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=6$q$);
SELECT 'tinyint-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_tinyint WHERE id=7$q$);
SELECT 'tinyint-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=0$q$);
SELECT 'tinyint-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=1$q$);
SELECT 'tinyint-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=2$q$);
SELECT 'tinyint-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=3$q$);
SELECT 'tinyint-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=4$q$);
SELECT 'tinyint-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=5$q$);
SELECT 'tinyint-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=6$q$);
SELECT 'tinyint-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_tinyint WHERE id=7$q$);
-- copy copy-tinyint-text
\o |python3 -c "import sys;print('copy-tinyint-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_tinyint(a) TO STDOUT (FORMAT text);
\o
-- copy copy-tinyint-csv
\o |python3 -c "import sys;print('copy-tinyint-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_tinyint(a) TO STDOUT (FORMAT csv);
\o

SELECT 'smallint-table', observe($q$CREATE TABLE values_smallint(id INT,a smallint[])$q$);
SELECT 'smallint-store', observe($q$INSERT INTO values_smallint VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"-32768"}'),(4,'{"32767",NULL}'),(5,'{NULL,"-32768","32767"}'),(6,'{"-32768","-32768","32767",NULL}'),(7,'{"32767","-32768","32767"}')$q$);
SELECT 'smallint-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=0$q$);
SELECT 'smallint-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=1$q$);
SELECT 'smallint-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=2$q$);
SELECT 'smallint-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=3$q$);
SELECT 'smallint-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=4$q$);
SELECT 'smallint-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=5$q$);
SELECT 'smallint-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=6$q$);
SELECT 'smallint-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_smallint WHERE id=7$q$);
SELECT 'smallint-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=0$q$);
SELECT 'smallint-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=1$q$);
SELECT 'smallint-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=2$q$);
SELECT 'smallint-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=3$q$);
SELECT 'smallint-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=4$q$);
SELECT 'smallint-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=5$q$);
SELECT 'smallint-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=6$q$);
SELECT 'smallint-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_smallint WHERE id=7$q$);
SELECT 'smallint-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=0$q$);
SELECT 'smallint-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=1$q$);
SELECT 'smallint-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=2$q$);
SELECT 'smallint-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=3$q$);
SELECT 'smallint-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=4$q$);
SELECT 'smallint-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=5$q$);
SELECT 'smallint-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=6$q$);
SELECT 'smallint-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_smallint WHERE id=7$q$);
-- copy copy-smallint-text
\o |python3 -c "import sys;print('copy-smallint-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_smallint(a) TO STDOUT (FORMAT text);
\o
-- copy copy-smallint-csv
\o |python3 -c "import sys;print('copy-smallint-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_smallint(a) TO STDOUT (FORMAT csv);
\o

SELECT 'integer-table', observe($q$CREATE TABLE values_integer(id INT,a integer[])$q$);
SELECT 'integer-store', observe($q$INSERT INTO values_integer VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"-5"}'),(4,'{"1234",NULL}'),(5,'{NULL,"-5","1234"}'),(6,'{"-5","-5","1234",NULL}'),(7,'{"1234","-5","1234"}')$q$);
SELECT 'integer-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=0$q$);
SELECT 'integer-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=1$q$);
SELECT 'integer-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=2$q$);
SELECT 'integer-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=3$q$);
SELECT 'integer-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=4$q$);
SELECT 'integer-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=5$q$);
SELECT 'integer-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=6$q$);
SELECT 'integer-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_integer WHERE id=7$q$);
SELECT 'integer-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=0$q$);
SELECT 'integer-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=1$q$);
SELECT 'integer-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=2$q$);
SELECT 'integer-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=3$q$);
SELECT 'integer-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=4$q$);
SELECT 'integer-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=5$q$);
SELECT 'integer-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=6$q$);
SELECT 'integer-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_integer WHERE id=7$q$);
SELECT 'integer-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=0$q$);
SELECT 'integer-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=1$q$);
SELECT 'integer-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=2$q$);
SELECT 'integer-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=3$q$);
SELECT 'integer-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=4$q$);
SELECT 'integer-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=5$q$);
SELECT 'integer-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=6$q$);
SELECT 'integer-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_integer WHERE id=7$q$);
-- copy copy-integer-text
\o |python3 -c "import sys;print('copy-integer-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_integer(a) TO STDOUT (FORMAT text);
\o
-- copy copy-integer-csv
\o |python3 -c "import sys;print('copy-integer-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_integer(a) TO STDOUT (FORMAT csv);
\o

SELECT 'bigint-table', observe($q$CREATE TABLE values_bigint(id INT,a bigint[])$q$);
SELECT 'bigint-store', observe($q$INSERT INTO values_bigint VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"-22222222222"}'),(4,'{"6666666666",NULL}'),(5,'{NULL,"-22222222222","6666666666"}'),(6,'{"-22222222222","-22222222222","6666666666",NULL}'),(7,'{"6666666666","-22222222222","6666666666"}')$q$);
SELECT 'bigint-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=0$q$);
SELECT 'bigint-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=1$q$);
SELECT 'bigint-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=2$q$);
SELECT 'bigint-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=3$q$);
SELECT 'bigint-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=4$q$);
SELECT 'bigint-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=5$q$);
SELECT 'bigint-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=6$q$);
SELECT 'bigint-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bigint WHERE id=7$q$);
SELECT 'bigint-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=0$q$);
SELECT 'bigint-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=1$q$);
SELECT 'bigint-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=2$q$);
SELECT 'bigint-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=3$q$);
SELECT 'bigint-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=4$q$);
SELECT 'bigint-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=5$q$);
SELECT 'bigint-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=6$q$);
SELECT 'bigint-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_bigint WHERE id=7$q$);
SELECT 'bigint-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=0$q$);
SELECT 'bigint-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=1$q$);
SELECT 'bigint-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=2$q$);
SELECT 'bigint-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=3$q$);
SELECT 'bigint-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=4$q$);
SELECT 'bigint-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=5$q$);
SELECT 'bigint-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=6$q$);
SELECT 'bigint-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bigint WHERE id=7$q$);
-- copy copy-bigint-text
\o |python3 -c "import sys;print('copy-bigint-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_bigint(a) TO STDOUT (FORMAT text);
\o
-- copy copy-bigint-csv
\o |python3 -c "import sys;print('copy-bigint-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_bigint(a) TO STDOUT (FORMAT csv);
\o

SELECT 'real-table', observe($q$CREATE TABLE values_real(id INT,a real[])$q$);
SELECT 'real-store', observe($q$INSERT INTO values_real VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"1.25"}'),(4,'{"-3.5",NULL}'),(5,'{NULL,"1.25","-3.5"}'),(6,'{"1.25","1.25","-3.5",NULL}'),(7,'{"-3.5","1.25","-3.5"}')$q$);
SELECT 'real-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=0$q$);
SELECT 'real-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=1$q$);
SELECT 'real-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=2$q$);
SELECT 'real-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=3$q$);
SELECT 'real-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=4$q$);
SELECT 'real-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=5$q$);
SELECT 'real-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=6$q$);
SELECT 'real-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_real WHERE id=7$q$);
SELECT 'real-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=0$q$);
SELECT 'real-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=1$q$);
SELECT 'real-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=2$q$);
SELECT 'real-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=3$q$);
SELECT 'real-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=4$q$);
SELECT 'real-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=5$q$);
SELECT 'real-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=6$q$);
SELECT 'real-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_real WHERE id=7$q$);
SELECT 'real-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=0$q$);
SELECT 'real-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=1$q$);
SELECT 'real-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=2$q$);
SELECT 'real-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=3$q$);
SELECT 'real-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=4$q$);
SELECT 'real-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=5$q$);
SELECT 'real-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=6$q$);
SELECT 'real-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_real WHERE id=7$q$);
-- copy copy-real-text
\o |python3 -c "import sys;print('copy-real-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_real(a) TO STDOUT (FORMAT text);
\o
-- copy copy-real-csv
\o |python3 -c "import sys;print('copy-real-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_real(a) TO STDOUT (FORMAT csv);
\o

SELECT 'double-table', observe($q$CREATE TABLE values_double(id INT,a double precision[])$q$);
SELECT 'double-store', observe($q$INSERT INTO values_double VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"0.125"}'),(4,'{"-1.5",NULL}'),(5,'{NULL,"0.125","-1.5"}'),(6,'{"0.125","0.125","-1.5",NULL}'),(7,'{"-1.5","0.125","-1.5"}')$q$);
SELECT 'double-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=0$q$);
SELECT 'double-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=1$q$);
SELECT 'double-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=2$q$);
SELECT 'double-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=3$q$);
SELECT 'double-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=4$q$);
SELECT 'double-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=5$q$);
SELECT 'double-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=6$q$);
SELECT 'double-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_double WHERE id=7$q$);
SELECT 'double-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=0$q$);
SELECT 'double-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=1$q$);
SELECT 'double-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=2$q$);
SELECT 'double-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=3$q$);
SELECT 'double-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=4$q$);
SELECT 'double-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=5$q$);
SELECT 'double-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=6$q$);
SELECT 'double-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_double WHERE id=7$q$);
SELECT 'double-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=0$q$);
SELECT 'double-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=1$q$);
SELECT 'double-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=2$q$);
SELECT 'double-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=3$q$);
SELECT 'double-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=4$q$);
SELECT 'double-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=5$q$);
SELECT 'double-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=6$q$);
SELECT 'double-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_double WHERE id=7$q$);
-- copy copy-double-text
\o |python3 -c "import sys;print('copy-double-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_double(a) TO STDOUT (FORMAT text);
\o
-- copy copy-double-csv
\o |python3 -c "import sys;print('copy-double-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_double(a) TO STDOUT (FORMAT csv);
\o

SELECT 'numeric-table', observe($q$CREATE TABLE values_numeric(id INT,a numeric(8,2)[])$q$);
SELECT 'numeric-store', observe($q$INSERT INTO values_numeric VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"77.50"}'),(4,'{"-1.00",NULL}'),(5,'{NULL,"77.50","-1.00"}'),(6,'{"77.50","77.50","-1.00",NULL}'),(7,'{"-1.00","77.50","-1.00"}')$q$);
SELECT 'numeric-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=0$q$);
SELECT 'numeric-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=1$q$);
SELECT 'numeric-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=2$q$);
SELECT 'numeric-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=3$q$);
SELECT 'numeric-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=4$q$);
SELECT 'numeric-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=5$q$);
SELECT 'numeric-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=6$q$);
SELECT 'numeric-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_numeric WHERE id=7$q$);
SELECT 'numeric-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=0$q$);
SELECT 'numeric-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=1$q$);
SELECT 'numeric-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=2$q$);
SELECT 'numeric-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=3$q$);
SELECT 'numeric-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=4$q$);
SELECT 'numeric-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=5$q$);
SELECT 'numeric-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=6$q$);
SELECT 'numeric-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_numeric WHERE id=7$q$);
SELECT 'numeric-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=0$q$);
SELECT 'numeric-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=1$q$);
SELECT 'numeric-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=2$q$);
SELECT 'numeric-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=3$q$);
SELECT 'numeric-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=4$q$);
SELECT 'numeric-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=5$q$);
SELECT 'numeric-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=6$q$);
SELECT 'numeric-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_numeric WHERE id=7$q$);
-- copy copy-numeric-text
\o |python3 -c "import sys;print('copy-numeric-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_numeric(a) TO STDOUT (FORMAT text);
\o
-- copy copy-numeric-csv
\o |python3 -c "import sys;print('copy-numeric-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_numeric(a) TO STDOUT (FORMAT csv);
\o

SELECT 'text-table', observe($q$CREATE TABLE values_text(id INT,a text[])$q$);
SELECT 'text-store', observe($q$INSERT INTO values_text VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"a,b"}'),(4,'{"NULL",NULL}'),(5,'{NULL,"a,b","NULL"}'),(6,'{"a,b","a,b","NULL",NULL}'),(7,'{"NULL","a,b","NULL"}'),(8,'{"","null","NULL","{","}","can''t"}'),(9,'{"	","\"","\\","a,b","π"," 😀 ",NULL}')$q$);
SELECT 'text-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=0$q$);
SELECT 'text-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=1$q$);
SELECT 'text-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=2$q$);
SELECT 'text-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=3$q$);
SELECT 'text-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=4$q$);
SELECT 'text-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=5$q$);
SELECT 'text-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=6$q$);
SELECT 'text-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=7$q$);
SELECT 'text-array_to_json-8', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=8$q$);
SELECT 'text-array_to_json-9', observe($q$SELECT (array_to_json(a))::TEXT FROM values_text WHERE id=9$q$);
SELECT 'text-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=0$q$);
SELECT 'text-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=1$q$);
SELECT 'text-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=2$q$);
SELECT 'text-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=3$q$);
SELECT 'text-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=4$q$);
SELECT 'text-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=5$q$);
SELECT 'text-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=6$q$);
SELECT 'text-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=7$q$);
SELECT 'text-to_json-8', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=8$q$);
SELECT 'text-to_json-9', observe($q$SELECT (to_json(a))::TEXT FROM values_text WHERE id=9$q$);
SELECT 'text-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=0$q$);
SELECT 'text-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=1$q$);
SELECT 'text-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=2$q$);
SELECT 'text-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=3$q$);
SELECT 'text-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=4$q$);
SELECT 'text-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=5$q$);
SELECT 'text-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=6$q$);
SELECT 'text-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=7$q$);
SELECT 'text-to_jsonb-8', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=8$q$);
SELECT 'text-to_jsonb-9', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_text WHERE id=9$q$);
-- copy copy-text-text
\o |python3 -c "import sys;print('copy-text-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_text(a) TO STDOUT (FORMAT text);
\o
-- copy copy-text-csv
\o |python3 -c "import sys;print('copy-text-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_text(a) TO STDOUT (FORMAT csv);
\o

SELECT 'varchar-table', observe($q$CREATE TABLE values_varchar(id INT,a varchar(12)[])$q$);
SELECT 'varchar-store', observe($q$INSERT INTO values_varchar VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{" hello "}'),(4,'{"café",NULL}'),(5,'{NULL," hello ","café"}'),(6,'{" hello "," hello ","café",NULL}'),(7,'{"café"," hello ","café"}')$q$);
SELECT 'varchar-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=0$q$);
SELECT 'varchar-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=1$q$);
SELECT 'varchar-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=2$q$);
SELECT 'varchar-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=3$q$);
SELECT 'varchar-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=4$q$);
SELECT 'varchar-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=5$q$);
SELECT 'varchar-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=6$q$);
SELECT 'varchar-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_varchar WHERE id=7$q$);
SELECT 'varchar-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=0$q$);
SELECT 'varchar-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=1$q$);
SELECT 'varchar-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=2$q$);
SELECT 'varchar-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=3$q$);
SELECT 'varchar-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=4$q$);
SELECT 'varchar-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=5$q$);
SELECT 'varchar-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=6$q$);
SELECT 'varchar-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_varchar WHERE id=7$q$);
SELECT 'varchar-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=0$q$);
SELECT 'varchar-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=1$q$);
SELECT 'varchar-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=2$q$);
SELECT 'varchar-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=3$q$);
SELECT 'varchar-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=4$q$);
SELECT 'varchar-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=5$q$);
SELECT 'varchar-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=6$q$);
SELECT 'varchar-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_varchar WHERE id=7$q$);
-- copy copy-varchar-text
\o |python3 -c "import sys;print('copy-varchar-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_varchar(a) TO STDOUT (FORMAT text);
\o
-- copy copy-varchar-csv
\o |python3 -c "import sys;print('copy-varchar-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_varchar(a) TO STDOUT (FORMAT csv);
\o

SELECT 'char-table', observe($q$CREATE TABLE values_char(id INT,a char(5)[])$q$);
SELECT 'char-store', observe($q$INSERT INTO values_char VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"ax"}'),(4,'{"y,z",NULL}'),(5,'{NULL,"ax","y,z"}'),(6,'{"ax","ax","y,z",NULL}'),(7,'{"y,z","ax","y,z"}')$q$);
SELECT 'char-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=0$q$);
SELECT 'char-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=1$q$);
SELECT 'char-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=2$q$);
SELECT 'char-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=3$q$);
SELECT 'char-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=4$q$);
SELECT 'char-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=5$q$);
SELECT 'char-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=6$q$);
SELECT 'char-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_char WHERE id=7$q$);
SELECT 'char-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=0$q$);
SELECT 'char-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=1$q$);
SELECT 'char-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=2$q$);
SELECT 'char-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=3$q$);
SELECT 'char-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=4$q$);
SELECT 'char-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=5$q$);
SELECT 'char-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=6$q$);
SELECT 'char-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_char WHERE id=7$q$);
SELECT 'char-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=0$q$);
SELECT 'char-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=1$q$);
SELECT 'char-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=2$q$);
SELECT 'char-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=3$q$);
SELECT 'char-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=4$q$);
SELECT 'char-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=5$q$);
SELECT 'char-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=6$q$);
SELECT 'char-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_char WHERE id=7$q$);
-- copy copy-char-text
\o |python3 -c "import sys;print('copy-char-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_char(a) TO STDOUT (FORMAT text);
\o
-- copy copy-char-csv
\o |python3 -c "import sys;print('copy-char-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_char(a) TO STDOUT (FORMAT csv);
\o

SELECT 'bytea-table', observe($q$CREATE TABLE values_bytea(id INT,a bytea[])$q$);
SELECT 'bytea-store', observe($q$INSERT INTO values_bytea VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"\\x00ff"}'),(4,'{"\\x015c",NULL}'),(5,'{NULL,"\\x00ff","\\x015c"}'),(6,'{"\\x00ff","\\x00ff","\\x015c",NULL}'),(7,'{"\\x015c","\\x00ff","\\x015c"}')$q$);
SELECT 'bytea-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=0$q$);
SELECT 'bytea-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=1$q$);
SELECT 'bytea-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=2$q$);
SELECT 'bytea-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=3$q$);
SELECT 'bytea-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=4$q$);
SELECT 'bytea-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=5$q$);
SELECT 'bytea-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=6$q$);
SELECT 'bytea-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_bytea WHERE id=7$q$);
SELECT 'bytea-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=0$q$);
SELECT 'bytea-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=1$q$);
SELECT 'bytea-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=2$q$);
SELECT 'bytea-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=3$q$);
SELECT 'bytea-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=4$q$);
SELECT 'bytea-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=5$q$);
SELECT 'bytea-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=6$q$);
SELECT 'bytea-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_bytea WHERE id=7$q$);
SELECT 'bytea-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=0$q$);
SELECT 'bytea-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=1$q$);
SELECT 'bytea-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=2$q$);
SELECT 'bytea-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=3$q$);
SELECT 'bytea-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=4$q$);
SELECT 'bytea-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=5$q$);
SELECT 'bytea-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=6$q$);
SELECT 'bytea-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_bytea WHERE id=7$q$);
-- copy copy-bytea-text
\o |python3 -c "import sys;print('copy-bytea-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_bytea(a) TO STDOUT (FORMAT text);
\o
-- copy copy-bytea-csv
\o |python3 -c "import sys;print('copy-bytea-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_bytea(a) TO STDOUT (FORMAT csv);
\o

SELECT 'date-table', observe($q$CREATE TABLE values_date(id INT,a date[])$q$);
SELECT 'date-store', observe($q$INSERT INTO values_date VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"2024-02-29"}'),(4,'{"2000-01-01",NULL}'),(5,'{NULL,"2024-02-29","2000-01-01"}'),(6,'{"2024-02-29","2024-02-29","2000-01-01",NULL}'),(7,'{"2000-01-01","2024-02-29","2000-01-01"}')$q$);
SELECT 'date-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=0$q$);
SELECT 'date-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=1$q$);
SELECT 'date-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=2$q$);
SELECT 'date-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=3$q$);
SELECT 'date-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=4$q$);
SELECT 'date-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=5$q$);
SELECT 'date-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=6$q$);
SELECT 'date-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_date WHERE id=7$q$);
SELECT 'date-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=0$q$);
SELECT 'date-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=1$q$);
SELECT 'date-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=2$q$);
SELECT 'date-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=3$q$);
SELECT 'date-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=4$q$);
SELECT 'date-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=5$q$);
SELECT 'date-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=6$q$);
SELECT 'date-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_date WHERE id=7$q$);
SELECT 'date-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=0$q$);
SELECT 'date-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=1$q$);
SELECT 'date-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=2$q$);
SELECT 'date-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=3$q$);
SELECT 'date-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=4$q$);
SELECT 'date-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=5$q$);
SELECT 'date-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=6$q$);
SELECT 'date-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_date WHERE id=7$q$);
-- copy copy-date-text
\o |python3 -c "import sys;print('copy-date-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_date(a) TO STDOUT (FORMAT text);
\o
-- copy copy-date-csv
\o |python3 -c "import sys;print('copy-date-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_date(a) TO STDOUT (FORMAT csv);
\o

SELECT 'time-table', observe($q$CREATE TABLE values_time(id INT,a time[])$q$);
SELECT 'time-store', observe($q$INSERT INTO values_time VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"10:20:30.125"}'),(4,'{"00:00:00",NULL}'),(5,'{NULL,"10:20:30.125","00:00:00"}'),(6,'{"10:20:30.125","10:20:30.125","00:00:00",NULL}'),(7,'{"00:00:00","10:20:30.125","00:00:00"}')$q$);
SELECT 'time-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=0$q$);
SELECT 'time-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=1$q$);
SELECT 'time-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=2$q$);
SELECT 'time-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=3$q$);
SELECT 'time-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=4$q$);
SELECT 'time-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=5$q$);
SELECT 'time-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=6$q$);
SELECT 'time-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_time WHERE id=7$q$);
SELECT 'time-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=0$q$);
SELECT 'time-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=1$q$);
SELECT 'time-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=2$q$);
SELECT 'time-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=3$q$);
SELECT 'time-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=4$q$);
SELECT 'time-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=5$q$);
SELECT 'time-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=6$q$);
SELECT 'time-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_time WHERE id=7$q$);
SELECT 'time-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=0$q$);
SELECT 'time-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=1$q$);
SELECT 'time-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=2$q$);
SELECT 'time-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=3$q$);
SELECT 'time-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=4$q$);
SELECT 'time-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=5$q$);
SELECT 'time-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=6$q$);
SELECT 'time-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_time WHERE id=7$q$);
-- copy copy-time-text
\o |python3 -c "import sys;print('copy-time-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_time(a) TO STDOUT (FORMAT text);
\o
-- copy copy-time-csv
\o |python3 -c "import sys;print('copy-time-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_time(a) TO STDOUT (FORMAT csv);
\o

SELECT 'timestamp-table', observe($q$CREATE TABLE values_timestamp(id INT,a timestamp[])$q$);
SELECT 'timestamp-store', observe($q$INSERT INTO values_timestamp VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"2024-01-01 10:00:01"}'),(4,'{"2023-10-31 11:15:00.5",NULL}'),(5,'{NULL,"2024-01-01 10:00:01","2023-10-31 11:15:00.5"}'),(6,'{"2024-01-01 10:00:01","2024-01-01 10:00:01","2023-10-31 11:15:00.5",NULL}'),(7,'{"2023-10-31 11:15:00.5","2024-01-01 10:00:01","2023-10-31 11:15:00.5"}')$q$);
SELECT 'timestamp-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=0$q$);
SELECT 'timestamp-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=1$q$);
SELECT 'timestamp-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=2$q$);
SELECT 'timestamp-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=3$q$);
SELECT 'timestamp-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=4$q$);
SELECT 'timestamp-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=5$q$);
SELECT 'timestamp-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=6$q$);
SELECT 'timestamp-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamp WHERE id=7$q$);
SELECT 'timestamp-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=0$q$);
SELECT 'timestamp-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=1$q$);
SELECT 'timestamp-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=2$q$);
SELECT 'timestamp-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=3$q$);
SELECT 'timestamp-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=4$q$);
SELECT 'timestamp-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=5$q$);
SELECT 'timestamp-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=6$q$);
SELECT 'timestamp-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamp WHERE id=7$q$);
SELECT 'timestamp-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=0$q$);
SELECT 'timestamp-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=1$q$);
SELECT 'timestamp-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=2$q$);
SELECT 'timestamp-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=3$q$);
SELECT 'timestamp-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=4$q$);
SELECT 'timestamp-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=5$q$);
SELECT 'timestamp-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=6$q$);
SELECT 'timestamp-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamp WHERE id=7$q$);
-- copy copy-timestamp-text
\o |python3 -c "import sys;print('copy-timestamp-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_timestamp(a) TO STDOUT (FORMAT text);
\o
-- copy copy-timestamp-csv
\o |python3 -c "import sys;print('copy-timestamp-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_timestamp(a) TO STDOUT (FORMAT csv);
\o

SELECT 'timestamptz-table', observe($q$CREATE TABLE values_timestamptz(id INT,a timestamptz[])$q$);
SELECT 'timestamptz-store', observe($q$INSERT INTO values_timestamptz VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"2020-01-01 00:00:00+00"}'),(4,'{"2024-02-29 12:34:56+00",NULL}'),(5,'{NULL,"2020-01-01 00:00:00+00","2024-02-29 12:34:56+00"}'),(6,'{"2020-01-01 00:00:00+00","2020-01-01 00:00:00+00","2024-02-29 12:34:56+00",NULL}'),(7,'{"2024-02-29 12:34:56+00","2020-01-01 00:00:00+00","2024-02-29 12:34:56+00"}')$q$);
SELECT 'timestamptz-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=0$q$);
SELECT 'timestamptz-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=1$q$);
SELECT 'timestamptz-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=2$q$);
SELECT 'timestamptz-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=3$q$);
SELECT 'timestamptz-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=4$q$);
SELECT 'timestamptz-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=5$q$);
SELECT 'timestamptz-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=6$q$);
SELECT 'timestamptz-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_timestamptz WHERE id=7$q$);
SELECT 'timestamptz-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=0$q$);
SELECT 'timestamptz-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=1$q$);
SELECT 'timestamptz-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=2$q$);
SELECT 'timestamptz-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=3$q$);
SELECT 'timestamptz-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=4$q$);
SELECT 'timestamptz-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=5$q$);
SELECT 'timestamptz-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=6$q$);
SELECT 'timestamptz-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_timestamptz WHERE id=7$q$);
SELECT 'timestamptz-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=0$q$);
SELECT 'timestamptz-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=1$q$);
SELECT 'timestamptz-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=2$q$);
SELECT 'timestamptz-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=3$q$);
SELECT 'timestamptz-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=4$q$);
SELECT 'timestamptz-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=5$q$);
SELECT 'timestamptz-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=6$q$);
SELECT 'timestamptz-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_timestamptz WHERE id=7$q$);
-- copy copy-timestamptz-text
\o |python3 -c "import sys;print('copy-timestamptz-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_timestamptz(a) TO STDOUT (FORMAT text);
\o
-- copy copy-timestamptz-csv
\o |python3 -c "import sys;print('copy-timestamptz-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_timestamptz(a) TO STDOUT (FORMAT csv);
\o

SELECT 'interval-table', observe($q$CREATE TABLE values_interval(id INT,a interval[])$q$);
SELECT 'interval-store', observe($q$INSERT INTO values_interval VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"01:02:03"}'),(4,'{"2 days 03:04:05",NULL}'),(5,'{NULL,"01:02:03","2 days 03:04:05"}'),(6,'{"01:02:03","01:02:03","2 days 03:04:05",NULL}'),(7,'{"2 days 03:04:05","01:02:03","2 days 03:04:05"}')$q$);
SELECT 'interval-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=0$q$);
SELECT 'interval-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=1$q$);
SELECT 'interval-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=2$q$);
SELECT 'interval-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=3$q$);
SELECT 'interval-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=4$q$);
SELECT 'interval-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=5$q$);
SELECT 'interval-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=6$q$);
SELECT 'interval-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_interval WHERE id=7$q$);
SELECT 'interval-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=0$q$);
SELECT 'interval-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=1$q$);
SELECT 'interval-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=2$q$);
SELECT 'interval-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=3$q$);
SELECT 'interval-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=4$q$);
SELECT 'interval-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=5$q$);
SELECT 'interval-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=6$q$);
SELECT 'interval-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_interval WHERE id=7$q$);
SELECT 'interval-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=0$q$);
SELECT 'interval-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=1$q$);
SELECT 'interval-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=2$q$);
SELECT 'interval-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=3$q$);
SELECT 'interval-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=4$q$);
SELECT 'interval-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=5$q$);
SELECT 'interval-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=6$q$);
SELECT 'interval-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_interval WHERE id=7$q$);
-- copy copy-interval-text
\o |python3 -c "import sys;print('copy-interval-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_interval(a) TO STDOUT (FORMAT text);
\o
-- copy copy-interval-csv
\o |python3 -c "import sys;print('copy-interval-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_interval(a) TO STDOUT (FORMAT csv);
\o

SELECT 'uuid-table', observe($q$CREATE TABLE values_uuid(id INT,a uuid[])$q$);
SELECT 'uuid-store', observe($q$INSERT INTO values_uuid VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"01234567-89ab-cdef-0123-456789abcdef"}'),(4,'{"00000000-0000-0000-0000-000000000000",NULL}'),(5,'{NULL,"01234567-89ab-cdef-0123-456789abcdef","00000000-0000-0000-0000-000000000000"}'),(6,'{"01234567-89ab-cdef-0123-456789abcdef","01234567-89ab-cdef-0123-456789abcdef","00000000-0000-0000-0000-000000000000",NULL}'),(7,'{"00000000-0000-0000-0000-000000000000","01234567-89ab-cdef-0123-456789abcdef","00000000-0000-0000-0000-000000000000"}')$q$);
SELECT 'uuid-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=0$q$);
SELECT 'uuid-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=1$q$);
SELECT 'uuid-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=2$q$);
SELECT 'uuid-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=3$q$);
SELECT 'uuid-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=4$q$);
SELECT 'uuid-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=5$q$);
SELECT 'uuid-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=6$q$);
SELECT 'uuid-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_uuid WHERE id=7$q$);
SELECT 'uuid-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=0$q$);
SELECT 'uuid-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=1$q$);
SELECT 'uuid-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=2$q$);
SELECT 'uuid-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=3$q$);
SELECT 'uuid-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=4$q$);
SELECT 'uuid-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=5$q$);
SELECT 'uuid-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=6$q$);
SELECT 'uuid-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_uuid WHERE id=7$q$);
SELECT 'uuid-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=0$q$);
SELECT 'uuid-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=1$q$);
SELECT 'uuid-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=2$q$);
SELECT 'uuid-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=3$q$);
SELECT 'uuid-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=4$q$);
SELECT 'uuid-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=5$q$);
SELECT 'uuid-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=6$q$);
SELECT 'uuid-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_uuid WHERE id=7$q$);
-- copy copy-uuid-text
\o |python3 -c "import sys;print('copy-uuid-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_uuid(a) TO STDOUT (FORMAT text);
\o
-- copy copy-uuid-csv
\o |python3 -c "import sys;print('copy-uuid-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_uuid(a) TO STDOUT (FORMAT csv);
\o

SELECT 'json-table', observe($q$CREATE TABLE values_json(id INT,a json[])$q$);
SELECT 'json-store', observe($q$INSERT INTO values_json VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"{\"a\":[1,2]}"}'),(4,'{"\"hi\"",NULL}'),(5,'{NULL,"{\"a\":[1,2]}","\"hi\""}'),(6,'{"{\"a\":[1,2]}","{\"a\":[1,2]}","\"hi\"",NULL}'),(7,'{"\"hi\"","{\"a\":[1,2]}","\"hi\""}')$q$);
SELECT 'json-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=0$q$);
SELECT 'json-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=1$q$);
SELECT 'json-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=2$q$);
SELECT 'json-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=3$q$);
SELECT 'json-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=4$q$);
SELECT 'json-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=5$q$);
SELECT 'json-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=6$q$);
SELECT 'json-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_json WHERE id=7$q$);
SELECT 'json-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=0$q$);
SELECT 'json-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=1$q$);
SELECT 'json-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=2$q$);
SELECT 'json-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=3$q$);
SELECT 'json-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=4$q$);
SELECT 'json-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=5$q$);
SELECT 'json-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=6$q$);
SELECT 'json-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_json WHERE id=7$q$);
SELECT 'json-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=0$q$);
SELECT 'json-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=1$q$);
SELECT 'json-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=2$q$);
SELECT 'json-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=3$q$);
SELECT 'json-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=4$q$);
SELECT 'json-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=5$q$);
SELECT 'json-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=6$q$);
SELECT 'json-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_json WHERE id=7$q$);
-- copy copy-json-text
\o |python3 -c "import sys;print('copy-json-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_json(a) TO STDOUT (FORMAT text);
\o
-- copy copy-json-csv
\o |python3 -c "import sys;print('copy-json-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_json(a) TO STDOUT (FORMAT csv);
\o

SELECT 'jsonb-table', observe($q$CREATE TABLE values_jsonb(id INT,a jsonb[])$q$);
SELECT 'jsonb-store', observe($q$INSERT INTO values_jsonb VALUES (0,NULL),(1,'{}'),(2,'{NULL}'),(3,'{"{\"b\": 2, \"a\": 1}"}'),(4,'{"[null, true]",NULL}'),(5,'{NULL,"{\"b\": 2, \"a\": 1}","[null, true]"}'),(6,'{"{\"b\": 2, \"a\": 1}","{\"b\": 2, \"a\": 1}","[null, true]",NULL}'),(7,'{"[null, true]","{\"b\": 2, \"a\": 1}","[null, true]"}')$q$);
SELECT 'jsonb-array_to_json-0', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=0$q$);
SELECT 'jsonb-array_to_json-1', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=1$q$);
SELECT 'jsonb-array_to_json-2', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=2$q$);
SELECT 'jsonb-array_to_json-3', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=3$q$);
SELECT 'jsonb-array_to_json-4', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=4$q$);
SELECT 'jsonb-array_to_json-5', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=5$q$);
SELECT 'jsonb-array_to_json-6', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=6$q$);
SELECT 'jsonb-array_to_json-7', observe($q$SELECT (array_to_json(a))::TEXT FROM values_jsonb WHERE id=7$q$);
SELECT 'jsonb-to_json-0', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=0$q$);
SELECT 'jsonb-to_json-1', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=1$q$);
SELECT 'jsonb-to_json-2', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=2$q$);
SELECT 'jsonb-to_json-3', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=3$q$);
SELECT 'jsonb-to_json-4', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=4$q$);
SELECT 'jsonb-to_json-5', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=5$q$);
SELECT 'jsonb-to_json-6', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=6$q$);
SELECT 'jsonb-to_json-7', observe($q$SELECT (to_json(a))::TEXT FROM values_jsonb WHERE id=7$q$);
SELECT 'jsonb-to_jsonb-0', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=0$q$);
SELECT 'jsonb-to_jsonb-1', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=1$q$);
SELECT 'jsonb-to_jsonb-2', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=2$q$);
SELECT 'jsonb-to_jsonb-3', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=3$q$);
SELECT 'jsonb-to_jsonb-4', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=4$q$);
SELECT 'jsonb-to_jsonb-5', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=5$q$);
SELECT 'jsonb-to_jsonb-6', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=6$q$);
SELECT 'jsonb-to_jsonb-7', observe($q$SELECT (to_jsonb(a))::TEXT FROM values_jsonb WHERE id=7$q$);
-- copy copy-jsonb-text
\o |python3 -c "import sys;print('copy-jsonb-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_jsonb(a) TO STDOUT (FORMAT text);
\o
-- copy copy-jsonb-csv
\o |python3 -c "import sys;print('copy-jsonb-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY values_jsonb(a) TO STDOUT (FORMAT csv);
\o

-- Query exports also exercise the view descriptor and generated values.
-- copy copy-view-text
\o |python3 -c "import sys;print('copy-view-text'+chr(9)+sys.stdin.buffer.read().hex())"
COPY (SELECT a,b FROM guard_view ORDER BY id) TO STDOUT (FORMAT text, DELIMITER '|');
\o
-- copy copy-view-csv
\o |python3 -c "import sys;print('copy-view-csv'+chr(9)+sys.stdin.buffer.read().hex())"
COPY (SELECT a,b FROM guard_view ORDER BY id) TO STDOUT (FORMAT csv, HEADER, FORCE_QUOTE *);
\o
ROLLBACK;
