-- PostgreSQL 16.4 (PGlite, Emscripten). Run each script in its own empty database with autocommit.
-- Results show PostgreSQL field names and types mapped to DatabaseType, then rows separated by semicolons.
-- Errors give SQLSTATE and the expected engine diagnostic. Dates and timestamps use ISO spelling.

-- Scalar, named table and record results
CREATE TABLE samples(id INT PRIMARY KEY, amount INT, label TEXT); -- OK
INSERT INTO samples VALUES (1,10,'a'),(2,20,'b'),(3,NULL,'c'),(4,-1,NULL); -- 4
CREATE TABLE calls(id INT PRIMARY KEY, arg INT); -- OK
INSERT INTO calls VALUES (1,0),(2,2),(3,NULL),(4,3),(5,2); -- 5
CREATE FUNCTION through_id(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE BEGIN ATOMIC SELECT id FROM samples WHERE id<=p ORDER BY id; END; -- OK
CREATE FUNCTION through_label(p INT) RETURNS SETOF TEXT STABLE LANGUAGE SQL BEGIN ATOMIC SELECT label FROM samples WHERE id<=p ORDER BY id; END; -- OK
CREATE FUNCTION labelled(p INT) RETURNS TABLE(num INT,tag TEXT) STABLE LANGUAGE SQL BEGIN ATOMIC SELECT id,label FROM samples WHERE id<=p ORDER BY id; END; -- OK
CREATE FUNCTION just_one(p INT) RETURNS TABLE(num INT) LANGUAGE SQL BEGIN ATOMIC SELECT p; END; -- OK
CREATE FUNCTION repeat_arg(p INT) RETURNS TABLE(arg INT,num INT,total INT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT p,id,p+p+id FROM samples WHERE id<=p ORDER BY id; END; -- OK
CREATE FUNCTION maybe_all(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE CALLED ON NULL INPUT BEGIN ATOMIC SELECT id FROM samples WHERE p IS NULL OR id=p ORDER BY id; END; -- OK
CREATE FUNCTION skip_null(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE STRICT BEGIN ATOMIC SELECT id FROM samples WHERE p IS NULL OR id=p ORDER BY id; END; -- OK
CREATE FUNCTION strict_pair(p INT,q INT) RETURNS TABLE(a INT,b INT) LANGUAGE SQL STRICT BEGIN ATOMIC SELECT p,q; END; -- OK
CREATE FUNCTION pair_up(p INT,q INT) RETURNS TABLE(a INT,b INT) LANGUAGE SQL CALLED ON NULL INPUT BEGIN ATOMIC SELECT p,q; END; -- OK
CREATE FUNCTION readings(p INT) RETURNS SETOF RECORD LANGUAGE SQL STABLE BEGIN ATOMIC SELECT id,label FROM samples WHERE id<=p ORDER BY id; END; -- OK
CREATE FUNCTION fixed_rows() RETURNS TABLE(k INT,v TEXT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT * FROM (VALUES (1,'one'),(2,'two')) r(id,label); END; -- OK
CREATE FUNCTION numbered(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE BEGIN ATOMIC SELECT n FROM generate_series(1,p) g(n); END; -- OK
CREATE FUNCTION param_values(p INT) RETURNS TABLE(a INT,b INT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT * FROM (VALUES (p,p),(0,p)) AS x(a,b); END; -- OK
CREATE FUNCTION param_series(p INT) RETURNS TABLE(n INT,idx BIGINT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT * FROM generate_series(p,1,-1) WITH ORDINALITY; END; -- OK
CREATE FUNCTION described(p INT) RETURNS TABLE(n INT,t TEXT) LANGUAGE SQL STABLE BEGIN ATOMIC SELECT num,tag FROM labelled(p) ORDER BY num; END; -- OK

-- Named outputs, NULL arguments, STRICT and empty sets
SELECT * FROM through_id(0); -- through_id:Int32 => empty
SELECT * FROM through_id(1); -- through_id:Int32 => 1
SELECT * FROM through_id(3); -- through_id:Int32 => 1;2;3
SELECT * FROM through_id(5); -- through_id:Int32 => 1;2;3;4
SELECT * FROM through_id(NULL); -- through_id:Int32 => empty
SELECT * FROM through_id(2) WITH ORDINALITY AS t; -- t:Int32,ordinality:Int64 => 1,1;2,2
SELECT COUNT(*) AS total FROM through_id(4); -- total:Int64 => 4
SELECT * FROM through_label(0); -- through_label:String => empty
SELECT * FROM through_label(1); -- through_label:String => a
SELECT * FROM through_label(3); -- through_label:String => a;b;c
SELECT * FROM through_label(5); -- through_label:String => a;b;c;NULL
SELECT * FROM through_label(NULL); -- through_label:String => empty
SELECT * FROM through_label(2) WITH ORDINALITY AS t; -- t:String,ordinality:Int64 => a,1;b,2
SELECT COUNT(*) AS total FROM through_label(4); -- total:Int64 => 4
SELECT * FROM labelled(0); -- num:Int32,tag:String => empty
SELECT * FROM labelled(1); -- num:Int32,tag:String => 1,a
SELECT * FROM labelled(3); -- num:Int32,tag:String => 1,a;2,b;3,c
SELECT * FROM labelled(5); -- num:Int32,tag:String => 1,a;2,b;3,c;4,NULL
SELECT * FROM labelled(NULL); -- num:Int32,tag:String => empty
SELECT * FROM labelled(2) WITH ORDINALITY AS t; -- num:Int32,tag:String,ordinality:Int64 => 1,a,1;2,b,2
SELECT COUNT(*) AS total FROM labelled(4); -- total:Int64 => 4
SELECT * FROM just_one(0); -- num:Int32 => 0
SELECT * FROM just_one(1); -- num:Int32 => 1
SELECT * FROM just_one(3); -- num:Int32 => 3
SELECT * FROM just_one(5); -- num:Int32 => 5
SELECT * FROM just_one(NULL); -- num:Int32 => NULL
SELECT * FROM just_one(2) WITH ORDINALITY AS t; -- num:Int32,ordinality:Int64 => 2,1
SELECT COUNT(*) AS total FROM just_one(4); -- total:Int64 => 1
SELECT * FROM repeat_arg(0); -- arg:Int32,num:Int32,total:Int32 => empty
SELECT * FROM repeat_arg(1); -- arg:Int32,num:Int32,total:Int32 => 1,1,3
SELECT * FROM repeat_arg(3); -- arg:Int32,num:Int32,total:Int32 => 3,1,7;3,2,8;3,3,9
SELECT * FROM repeat_arg(5); -- arg:Int32,num:Int32,total:Int32 => 5,1,11;5,2,12;5,3,13;5,4,14
SELECT * FROM repeat_arg(NULL); -- arg:Int32,num:Int32,total:Int32 => empty
SELECT * FROM repeat_arg(2) WITH ORDINALITY AS t; -- arg:Int32,num:Int32,total:Int32,ordinality:Int64 => 2,1,5,1;2,2,6,2
SELECT COUNT(*) AS total FROM repeat_arg(4); -- total:Int64 => 4
SELECT * FROM maybe_all(0); -- maybe_all:Int32 => empty
SELECT * FROM maybe_all(1); -- maybe_all:Int32 => 1
SELECT * FROM maybe_all(3); -- maybe_all:Int32 => 3
SELECT * FROM maybe_all(5); -- maybe_all:Int32 => empty
SELECT * FROM maybe_all(NULL); -- maybe_all:Int32 => 1;2;3;4
SELECT * FROM maybe_all(2) WITH ORDINALITY AS t; -- t:Int32,ordinality:Int64 => 2,1
SELECT COUNT(*) AS total FROM maybe_all(4); -- total:Int64 => 1
SELECT * FROM skip_null(0); -- skip_null:Int32 => empty
SELECT * FROM skip_null(1); -- skip_null:Int32 => 1
SELECT * FROM skip_null(3); -- skip_null:Int32 => 3
SELECT * FROM skip_null(5); -- skip_null:Int32 => empty
SELECT * FROM skip_null(NULL); -- skip_null:Int32 => empty
SELECT * FROM skip_null(2) WITH ORDINALITY AS t; -- t:Int32,ordinality:Int64 => 2,1
SELECT COUNT(*) AS total FROM skip_null(4); -- total:Int64 => 1
SELECT * FROM numbered(0); -- numbered:Int32 => empty
SELECT * FROM numbered(1); -- numbered:Int32 => 1
SELECT * FROM numbered(3); -- numbered:Int32 => 1;2;3
SELECT * FROM numbered(5); -- numbered:Int32 => 1;2;3;4;5
SELECT * FROM numbered(NULL); -- numbered:Int32 => empty
SELECT * FROM numbered(2) WITH ORDINALITY AS t; -- t:Int32,ordinality:Int64 => 1,1;2,2
SELECT COUNT(*) AS total FROM numbered(4); -- total:Int64 => 4
SELECT * FROM described(0); -- n:Int32,t:String => empty
SELECT * FROM described(1); -- n:Int32,t:String => 1,a
SELECT * FROM described(3); -- n:Int32,t:String => 1,a;2,b;3,c
SELECT * FROM described(5); -- n:Int32,t:String => 1,a;2,b;3,c;4,NULL
SELECT * FROM described(NULL); -- n:Int32,t:String => empty
SELECT * FROM described(2) WITH ORDINALITY AS t; -- n:Int32,t:String,ordinality:Int64 => 1,a,1;2,b,2
SELECT COUNT(*) AS total FROM described(4); -- total:Int64 => 4
SELECT * FROM strict_pair(NULL,1) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => empty
SELECT * FROM strict_pair(1,NULL) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => empty
SELECT * FROM strict_pair(NULL,NULL) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => empty
SELECT * FROM strict_pair(42,-4) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => 42,-4,1
SELECT * FROM strict_pair(1,2) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => 1,2,1
SELECT * FROM pair_up(NULL,1) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => NULL,1,1
SELECT * FROM pair_up(1,NULL) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => 1,NULL,1
SELECT * FROM pair_up(NULL,NULL) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => NULL,NULL,1
SELECT * FROM pair_up(42,-4) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => 42,-4,1
SELECT * FROM pair_up(1,2) WITH ORDINALITY; -- a:Int32,b:Int32,ordinality:Int64 => 1,2,1

-- Column lists, ordinality and record validation
SELECT * FROM fixed_rows(); -- k:Int32,v:String => 1,one;2,two
SELECT * FROM param_values(2); -- a:Int32,b:Int32 => 2,2;0,2
SELECT * FROM param_values(NULL); -- a:Int32,b:Int32 => NULL,NULL;0,NULL
SELECT * FROM param_series(4); -- n:Int32,idx:Int64 => 4,1;3,2;2,3;1,4
SELECT * FROM param_series(NULL); -- n:Int32,idx:Int64 => empty
SELECT * FROM param_series(0); -- n:Int32,idx:Int64 => empty
SELECT id,x.a,x.b FROM calls c, param_values(c.arg) x ORDER BY id,x.a NULLS LAST; -- id:Int32,a:Int32,b:Int32 => 1,0,0;1,0,0;2,0,2;2,2,2;3,0,NULL;3,NULL,NULL;4,0,3;4,3,3;5,0,2;5,2,2
SELECT id,x.n,x.idx FROM calls c LEFT JOIN param_series(c.arg) x ON TRUE ORDER BY id,x.idx; -- id:Int32,n:Int32,idx:Int64 => 1,NULL,NULL;2,2,1;2,1,2;3,NULL,NULL;4,3,1;4,2,2;4,1,3;5,2,1;5,1,2
SELECT * FROM fixed_rows() WITH ORDINALITY AS t(a,b,pos); -- a:Int32,b:String,pos:Int64 => 1,one,1;2,two,2
SELECT * FROM through_id(4) t; -- t:Int32 => 1;2;3;4
SELECT * FROM through_id(4) AS t(n); -- n:Int32 => 1;2;3;4
SELECT * FROM through_id(4) WITH ORDINALITY AS t(n); -- n:Int32,ordinality:Int64 => 1,1;2,2;3,3;4,4
SELECT * FROM labelled(4) AS t(n); -- n:Int32,tag:String => 1,a;2,b;3,c;4,NULL
SELECT * FROM labelled(4) WITH ORDINALITY AS t(k,v,pos); -- k:Int32,v:String,pos:Int64 => 1,a,1;2,b,2;3,c,3;4,NULL,4
SELECT * FROM labelled(4) WITH ORDINALITY AS t(k); -- k:Int32,tag:String,ordinality:Int64 => 1,a,1;2,b,2;3,c,3;4,NULL,4
SELECT * FROM just_one(7) t; -- num:Int32 => 7
SELECT * FROM readings(0) AS t(i INT,s TEXT); -- i:Int32,s:String => empty
SELECT * FROM readings(3) AS t(i INT,s TEXT); -- i:Int32,s:String => 1,a;2,b;3,c
SELECT * FROM readings(NULL) AS t(i INT,s TEXT); -- i:Int32,s:String => empty
SELECT * FROM readings(5) AS t(i INT,s TEXT); -- i:Int32,s:String => 1,a;2,b;3,c;4,NULL
SELECT * FROM readings(2) AS (i INT,s TEXT); -- i:Int32,s:String => 1,a;2,b
SELECT * FROM ROWS FROM (readings(2) AS (i INT,s TEXT)) WITH ORDINALITY; -- i:Int32,s:String,ordinality:Int64 => 1,a,1;2,b,2
SELECT * FROM ROWS FROM (readings(2) AS (i INT,s TEXT)) WITH ORDINALITY AS r(x,y,pos); -- x:Int32,y:String,pos:Int64 => 1,a,1;2,b,2
SELECT * FROM ROWS FROM (readings(2)) AS r(x INT,y TEXT); -- x:Int32,y:String => 1,a;2,b
SELECT * FROM readings(2); -- 42601 CS01093
SELECT * FROM readings(2) AS t(i INT); -- 42P13 CS01093
SELECT * FROM readings(2) AS t(i TEXT,s INT); -- 42P13 CS01093
SELECT * FROM readings(2) WITH ORDINALITY AS t(i INT,s TEXT); -- 42601 CS01093
SELECT * FROM labelled(2) AS t(i INT,s TEXT); -- 42601 CS01093
SELECT * FROM through_id(2) AS t(i INT); -- 42601 CS01093

-- Lateral calls, subqueries and repeated inputs
SELECT c.id,x.i FROM calls c,through_id(c.arg) x(i) ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 2,1;2,2;4,1;4,2;4,3;5,1;5,2
SELECT c.id,x.i FROM calls c LEFT JOIN through_id(c.arg) x(i) ON TRUE ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 1,NULL;2,1;2,2;3,NULL;4,1;4,2;4,3;5,1;5,2
SELECT c.id,x.i FROM calls c LEFT JOIN through_id(c.arg) x(i) ON x.i>1 ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 1,NULL;2,2;3,NULL;4,2;4,3;5,2
SELECT c.id,x.i FROM calls c CROSS JOIN LATERAL through_id(c.arg) x(i) ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 2,1;2,2;4,1;4,2;4,3;5,1;5,2
SELECT c.id,x.num,x.tag FROM calls c, labelled(c.arg) x ORDER BY c.id,x.num; -- id:Int32,num:Int32,tag:String => 2,1,a;2,2,b;4,1,a;4,2,b;4,3,c;5,1,a;5,2,b
SELECT c.id,x.num,x.tag,x.ordinality FROM calls c LEFT JOIN labelled(c.arg) WITH ORDINALITY x ON TRUE ORDER BY c.id,x.ordinality; -- id:Int32,num:Int32,tag:String,ordinality:Int64 => 1,NULL,NULL,NULL;2,1,a,1;2,2,b,2;3,NULL,NULL,NULL;4,1,a,1;4,2,b,2;4,3,c,3;5,1,a,1;5,2,b,2
SELECT c.id,x.i FROM calls c,skip_null(c.arg) x(i) ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 2,2;4,3;5,2
SELECT c.id,x.i FROM calls c,maybe_all(c.arg) x(i) ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 2,2;3,1;3,2;3,3;3,4;4,3;5,2
SELECT c.id,x.i FROM calls c LEFT JOIN skip_null(c.arg) x(i) ON TRUE ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 1,NULL;2,2;3,NULL;4,3;5,2
SELECT c.id,x.i FROM calls c LEFT JOIN maybe_all(c.arg) x(i) ON TRUE ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 1,NULL;2,2;3,1;3,2;3,3;3,4;4,3;5,2
SELECT c.id,x.i FROM calls c LEFT JOIN numbered(c.arg) x(i) ON TRUE ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 1,NULL;2,1;2,2;3,NULL;4,1;4,2;4,3;5,1;5,2
SELECT c.id,x.i FROM calls c, readings(c.arg) AS x(i INT,s TEXT) ORDER BY c.id,x.i; -- id:Int32,i:Int32 => 2,1;2,2;4,1;4,2;4,3;5,1;5,2
SELECT c.id,x.arg,x.num,x.total FROM calls c,repeat_arg(c.arg) x ORDER BY c.id,x.num; -- id:Int32,arg:Int32,num:Int32,total:Int32 => 2,2,1,5;2,2,2,6;4,3,1,7;4,3,2,8;4,3,3,9;5,2,1,5;5,2,2,6
SELECT c.id,x.a,x.b FROM calls c LEFT JOIN strict_pair(c.id,c.arg) x ON TRUE ORDER BY c.id; -- id:Int32,a:Int32,b:Int32 => 1,1,0;2,2,2;3,NULL,NULL;4,4,3;5,5,2
SELECT c.id,x.a,x.b FROM calls c LEFT JOIN pair_up(c.id,c.arg) x ON TRUE ORDER BY c.id; -- id:Int32,a:Int32,b:Int32 => 1,1,0;2,2,2;3,3,NULL;4,4,3;5,5,2
SELECT s.id,x.i FROM samples s JOIN through_id(3) x(i) ON x.i=s.id ORDER BY s.id; -- id:Int32,i:Int32 => 1,1;2,2;3,3
SELECT a.num,b.i FROM labelled(3) a, through_id(a.num) b(i) ORDER BY a.num,b.i; -- num:Int32,i:Int32 => 1,1;2,1;2,2;3,1;3,2;3,3
SELECT a.num,b.i FROM labelled(3) a CROSS JOIN through_id(2) b(i) ORDER BY a.num,b.i; -- num:Int32,i:Int32 => 1,1;1,2;2,1;2,2;3,1;3,2
SELECT id FROM calls WHERE arg IN (SELECT i FROM through_id(2) t(i)) ORDER BY id; -- id:Int32 => 2;5
SELECT id FROM calls c WHERE EXISTS (SELECT * FROM through_id(c.arg)) ORDER BY id; -- id:Int32 => 2;4;5
SELECT (SELECT MAX(i) FROM through_id(3) t(i)) AS n; -- n:Int32 => 3
SELECT * FROM through_id((SELECT MAX(id) FROM samples)); -- through_id:Int32 => 1;2;3;4
SELECT * FROM through_id(3) x(n) ORDER BY n DESC LIMIT 1; -- n:Int32 => 3
SELECT COUNT(tag) AS total FROM labelled(4); -- total:Int64 => 3
SELECT * FROM (SELECT * FROM labelled(3)) q ORDER BY num; -- num:Int32,tag:String => 1,a;2,b;3,c
SELECT x.i FROM calls c RIGHT JOIN through_id(c.arg) x(i) ON TRUE; -- 42P10 CS01072
SELECT x.i FROM through_id(c.arg) x(i),calls c; -- 42P01 CS01015

-- View expansion, replacement and statement snapshots
CREATE VIEW some_labels AS SELECT * FROM labelled(3) WITH ORDINALITY; -- OK
SELECT * FROM some_labels ORDER BY ordinality; -- num:Int32,tag:String,ordinality:Int64 => 1,a,1;2,b,2;3,c,3
CREATE VIEW numbers AS SELECT * FROM through_id(4) AS r(n); -- OK
SELECT * FROM numbers ORDER BY n; -- n:Int32 => 1;2;3;4
CREATE VIEW recorded AS SELECT * FROM readings(2) AS r(n INT,t TEXT); -- OK
SELECT * FROM recorded ORDER BY n; -- n:Int32,t:String => 1,a;2,b
CREATE OR REPLACE FUNCTION labelled(p INT) RETURNS TABLE(num INT,tag TEXT) STABLE LANGUAGE SQL BEGIN ATOMIC SELECT id,UPPER(label) FROM samples WHERE id<=p ORDER BY id; END; -- OK
SELECT num,tag FROM some_labels ORDER BY num; -- num:Int32,tag:String => 1,A;2,B;3,C
SELECT * FROM described(4) ORDER BY n; -- n:Int32,t:String => 1,A;2,B;3,C;4,NULL
CREATE OR REPLACE FUNCTION labelled(p INT) RETURNS TABLE(num INT,changed TEXT) STABLE LANGUAGE SQL BEGIN ATOMIC SELECT id,label FROM samples WHERE id<=p ORDER BY id; END; -- 42P13 CS03304
SELECT num,tag FROM some_labels ORDER BY num DESC; -- num:Int32,tag:String => 3,C;2,B;1,A
BEGIN; -- OK
INSERT INTO samples VALUES (5,40,'extra'); -- 1
SELECT * FROM labelled(5) ORDER BY num; -- num:Int32,tag:String => 1,A;2,B;3,C;4,NULL;5,EXTRA
ROLLBACK; -- OK
SELECT * FROM labelled(5) ORDER BY num DESC; -- num:Int32,tag:String => 4,NULL;3,C;2,B;1,A
