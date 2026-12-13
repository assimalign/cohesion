-- PostgreSQL 16.4 (PGlite, Emscripten). Run each script in its own empty database with autocommit.
-- Results show PostgreSQL field names and types mapped to DatabaseType, then rows separated by semicolons.
-- Errors give SQLSTATE and the expected engine diagnostic. Dates and timestamps use ISO spelling.

-- Common type in each position, including unknown literals and leading NULLs
SELECT * FROM (VALUES (1),(2)) AS v; -- column1:Int32 => 1;2
SELECT * FROM (VALUES (NULL),(2),(1)) AS v(n); -- n:Int32 => NULL;2;1
SELECT * FROM (VALUES (1,NULL),(NULL,1),(2,2)) AS v(a,b); -- a:Int32,b:Int32 => 1,NULL;NULL,1;2,2
SELECT * FROM (VALUES (2,'x'),(1,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Int32,column2:String => 2,x;1,y;NULL,z
SELECT * FROM (VALUES (CAST(1 AS BIGINT)),(4)) AS v; -- column1:Int64 => 1;4
SELECT * FROM (VALUES (NULL),(4),(CAST(1 AS BIGINT))) AS v(n); -- n:Int64 => NULL;4;1
SELECT * FROM (VALUES (CAST(1 AS BIGINT),NULL),(NULL,CAST(1 AS BIGINT)),(4,4)) AS v(a,b); -- a:Int64,b:Int64 => 1,NULL;NULL,1;4,4
SELECT * FROM (VALUES (4,'x'),(CAST(1 AS BIGINT),'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Int64,column2:String => 4,x;1,y;NULL,z
SELECT * FROM (VALUES (2147483648),(-1)) AS v; -- column1:Int64 => 2147483648;-1
SELECT * FROM (VALUES (NULL),(-1),(2147483648)) AS v(n); -- n:Int64 => NULL;-1;2147483648
SELECT * FROM (VALUES (2147483648,NULL),(NULL,2147483648),(-1,-1)) AS v(a,b); -- a:Int64,b:Int64 => 2147483648,NULL;NULL,2147483648;-1,-1
SELECT * FROM (VALUES (-1,'x'),(2147483648,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Int64,column2:String => -1,x;2147483648,y;NULL,z
SELECT * FROM (VALUES (1),(1.5)) AS v; -- column1:Decimal => 1;1.5
SELECT * FROM (VALUES (NULL),(1.5),(1)) AS v(n); -- n:Decimal => NULL;1.5;1
SELECT * FROM (VALUES (1,NULL),(NULL,1),(1.5,1.5)) AS v(a,b); -- a:Decimal,b:Decimal => 1,NULL;NULL,1;1.5,1.5
SELECT * FROM (VALUES (1.5,'x'),(1,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Decimal,column2:String => 1.5,x;1,y;NULL,z
SELECT * FROM (VALUES (0.125),(CAST(2 AS BIGINT))) AS v; -- column1:Decimal => 0.125;2
SELECT * FROM (VALUES (NULL),(CAST(2 AS BIGINT)),(0.125)) AS v(n); -- n:Decimal => NULL;2;0.125
SELECT * FROM (VALUES (0.125,NULL),(NULL,0.125),(CAST(2 AS BIGINT),CAST(2 AS BIGINT))) AS v(a,b); -- a:Decimal,b:Decimal => 0.125,NULL;NULL,0.125;2,2
SELECT * FROM (VALUES (CAST(2 AS BIGINT),'x'),(0.125,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Decimal,column2:String => 2,x;0.125,y;NULL,z
SELECT * FROM (VALUES (-0.25),(1.25)) AS v; -- column1:Decimal => -0.25;1.25
SELECT * FROM (VALUES (NULL),(1.25),(-0.25)) AS v(n); -- n:Decimal => NULL;1.25;-0.25
SELECT * FROM (VALUES (-0.25,NULL),(NULL,-0.25),(1.25,1.25)) AS v(a,b); -- a:Decimal,b:Decimal => -0.25,NULL;NULL,-0.25;1.25,1.25
SELECT * FROM (VALUES (1.25,'x'),(-0.25,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Decimal,column2:String => 1.25,x;-0.25,y;NULL,z
SELECT * FROM (VALUES (NULL),(NULL)) AS v; -- column1:String => NULL;NULL
SELECT * FROM (VALUES (NULL),(NULL),(NULL)) AS v(n); -- n:String => NULL;NULL;NULL
SELECT * FROM (VALUES (NULL,NULL),(NULL,NULL),(NULL,NULL)) AS v(a,b); -- a:String,b:String => NULL,NULL;NULL,NULL;NULL,NULL
SELECT * FROM (VALUES (NULL,'x'),(NULL,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:String,column2:String => NULL,x;NULL,y;NULL,z
SELECT * FROM (VALUES (TRUE),(FALSE)) AS v; -- column1:Boolean => true;false
SELECT * FROM (VALUES (NULL),(FALSE),(TRUE)) AS v(n); -- n:Boolean => NULL;false;true
SELECT * FROM (VALUES (TRUE,NULL),(NULL,TRUE),(FALSE,FALSE)) AS v(a,b); -- a:Boolean,b:Boolean => true,NULL;NULL,true;false,false
SELECT * FROM (VALUES (FALSE,'x'),(TRUE,'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Boolean,column2:String => false,x;true,y;NULL,z
SELECT * FROM (VALUES ('word'),('other')) AS v; -- column1:String => word;other
SELECT * FROM (VALUES (NULL),('other'),('word')) AS v(n); -- n:String => NULL;other;word
SELECT * FROM (VALUES ('word',NULL),(NULL,'word'),('other','other')) AS v(a,b); -- a:String,b:String => word,NULL;NULL,word;other,other
SELECT * FROM (VALUES ('other','x'),('word','y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:String,column2:String => other,x;word,y;NULL,z
SELECT * FROM (VALUES ('1'),(2)) AS v; -- column1:Int32 => 1;2
SELECT * FROM (VALUES (NULL),(2),('1')) AS v(n); -- n:Int32 => NULL;2;1
SELECT * FROM (VALUES ('1',NULL),(NULL,'1'),(2,2)) AS v(a,b); -- a:Int32,b:Int32 => 1,NULL;NULL,1;2,2
SELECT * FROM (VALUES (2,'x'),('1','y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Int32,column2:String => 2,x;1,y;NULL,z
SELECT * FROM (VALUES ('3.25'),(1.5)) AS v; -- column1:Decimal => 3.25;1.5
SELECT * FROM (VALUES (NULL),(1.5),('3.25')) AS v(n); -- n:Decimal => NULL;1.5;3.25
SELECT * FROM (VALUES ('3.25',NULL),(NULL,'3.25'),(1.5,1.5)) AS v(a,b); -- a:Decimal,b:Decimal => 3.25,NULL;NULL,3.25;1.5,1.5
SELECT * FROM (VALUES (1.5,'x'),('3.25','y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Decimal,column2:String => 1.5,x;3.25,y;NULL,z
SELECT * FROM (VALUES (CAST('text' AS TEXT)),('test')) AS v; -- column1:String => text;test
SELECT * FROM (VALUES (NULL),('test'),(CAST('text' AS TEXT))) AS v(n); -- n:String => NULL;test;text
SELECT * FROM (VALUES (CAST('text' AS TEXT),NULL),(NULL,CAST('text' AS TEXT)),('test','test')) AS v(a,b); -- a:String,b:String => text,NULL;NULL,text;test,test
SELECT * FROM (VALUES ('test','x'),(CAST('text' AS TEXT),'y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:String,column2:String => test,x;text,y;NULL,z
SELECT * FROM (VALUES (DATE '2024-01-01'),(DATE '2024-01-02')) AS v; -- column1:Date => 2024-01-01;2024-01-02
SELECT * FROM (VALUES (NULL),(DATE '2024-01-02'),(DATE '2024-01-01')) AS v(n); -- n:Date => NULL;2024-01-02;2024-01-01
SELECT * FROM (VALUES (DATE '2024-01-01',NULL),(NULL,DATE '2024-01-01'),(DATE '2024-01-02',DATE '2024-01-02')) AS v(a,b); -- a:Date,b:Date => 2024-01-01,NULL;NULL,2024-01-01;2024-01-02,2024-01-02
SELECT * FROM (VALUES (DATE '2024-01-02','x'),(DATE '2024-01-01','y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:Date,column2:String => 2024-01-02,x;2024-01-01,y;NULL,z
SELECT * FROM (VALUES (DATE '2024-01-01'),(TIMESTAMP '2024-01-02 12:34:56')) AS v; -- column1:DateTime => 2024-01-01 00:00:00.000;2024-01-02 12:34:56.000
SELECT * FROM (VALUES (NULL),(TIMESTAMP '2024-01-02 12:34:56'),(DATE '2024-01-01')) AS v(n); -- n:DateTime => NULL;2024-01-02 12:34:56.000;2024-01-01 00:00:00.000
SELECT * FROM (VALUES (DATE '2024-01-01',NULL),(NULL,DATE '2024-01-01'),(TIMESTAMP '2024-01-02 12:34:56',TIMESTAMP '2024-01-02 12:34:56')) AS v(a,b); -- a:DateTime,b:DateTime => 2024-01-01 00:00:00.000,NULL;NULL,2024-01-01 00:00:00.000;2024-01-02 12:34:56.000,2024-01-02 12:34:56.000
SELECT * FROM (VALUES (TIMESTAMP '2024-01-02 12:34:56','x'),(DATE '2024-01-01','y'),(NULL,'z')) AS v(n) ORDER BY column2; -- n:DateTime,column2:String => 2024-01-02 12:34:56.000,x;2024-01-01 00:00:00.000,y;NULL,z

-- Column aliases, scalar expressions and ordering
SELECT * FROM (VALUES (1),(2)); -- column1:Int32 => 1;2
SELECT * FROM (VALUES (1+1)); -- column1:Int32 => 2
SELECT * FROM (VALUES (1,'a',TRUE),(2,'b',FALSE)); -- column1:Int32,column2:String,column3:Boolean => 1,a,true;2,b,false
SELECT column1,column2 FROM (VALUES (1,'a'),(2,'b')) ORDER BY column1 DESC; -- column1:Int32,column2:String => 2,b;1,a
SELECT v.* FROM (VALUES (1,'one'),(2,'two')) v; -- column1:Int32,column2:String => 1,one;2,two
SELECT v.column1 FROM (VALUES (3),(1),(2)) v ORDER BY 1; -- column1:Int32 => 1;2;3
SELECT b,a FROM (VALUES (3,1),(1,2),(2,3)) AS v(a,b) ORDER BY a; -- b:Int32,a:Int32 => 2,1;3,2;1,3
SELECT * FROM (VALUES (0,1,2)) v(x,y); -- x:Int32,y:Int32,column3:Int32 => 0,1,2
SELECT * FROM (VALUES (2,'a'),(NULL,NULL),(1,'b')) AS v("Item","Label") ORDER BY "Item" NULLS FIRST; -- Item:Int32,Label:String => NULL,NULL;1,b;2,a
SELECT * FROM (VALUES (CAST(3 AS SMALLINT)),(CAST(4 AS SMALLINT))) AS t; -- column1:Int16 => 3;4
SELECT * FROM (VALUES (CAST(3 AS SMALLINT)),(4)) AS t; -- column1:Int32 => 3;4
SELECT * FROM (VALUES (CAST(3 AS NUMERIC)),(4),(5.5)) AS t; -- column1:Decimal => 3;4;5.5
SELECT * FROM (VALUES (NULL),(NULL),(7),(0.5)) AS t; -- column1:Decimal => NULL;NULL;7;0.5
SELECT * FROM (VALUES ('3'),(NULL),('4'),(5)) AS t; -- column1:Int32 => 3;NULL;4;5
SELECT * FROM (VALUES ('true'),(FALSE)) AS t; -- column1:Boolean => true;false
SELECT * FROM (VALUES (1,TRUE,'x'),(2.5,NULL,NULL),(NULL,FALSE,'y')) v; -- column1:Decimal,column2:Boolean,column3:String => 1,true,x;2.5,NULL,NULL;NULL,false,y
SELECT * FROM (VALUES (UPPER('cat')),(LOWER('CAT')),(NULL)) AS words(w); -- w:String => CAT;cat;NULL
SELECT * FROM (VALUES (CAST(1+2 AS INT)),(CAST(6-1 AS INT)),(CAST(2*8 AS INT))) AS v(n); -- n:Int32 => 3;5;16
SELECT * FROM (VALUES (COALESCE(NULL,3)),(CASE WHEN TRUE THEN 2 ELSE 0 END)) v(n); -- n:Int32 => 3;2
SELECT * FROM (VALUES (1),(2),(3)) v(n) WHERE n>1 ORDER BY n DESC; -- n:Int32 => 3;2
SELECT * FROM (VALUES (1),(2),(3)) v(n) WHERE n IS NULL; -- n:Int32 => empty
SELECT * FROM (VALUES (1),(NULL),(2)) v(n) WHERE n IS NOT NULL ORDER BY n; -- n:Int32 => 1;2
SELECT * FROM (VALUES (NULL),(1),(NULL)) v(n) WHERE n IS NULL; -- n:Int32 => NULL;NULL
SELECT DISTINCT n FROM (VALUES (1),(1),(2),(2),(NULL),(NULL)) v(n) ORDER BY n NULLS LAST; -- n:Int32 => 1;2;NULL
SELECT COUNT(*) AS total,COUNT(n) AS present FROM (VALUES (1),(2),(NULL)) v(n); -- total:Int64,present:Int64 => 3,2
SELECT MIN(n) AS lo,MAX(n) AS hi FROM (VALUES (1),(0.25),(NULL)) v(n); -- lo:Decimal,hi:Decimal => 0.25,1
SELECT n,COUNT(*) AS total FROM (VALUES (2),(1),(1),(2),(2),(3)) v(n) GROUP BY n ORDER BY n; -- n:Int32,total:Int64 => 1,2;2,3;3,1
SELECT n FROM (VALUES (2),(1),(1),(2),(2),(3)) v(n) GROUP BY n HAVING COUNT(*)>1 ORDER BY n; -- n:Int32 => 1;2
SELECT n FROM (VALUES (3),(4),(2),(1)) v(n) ORDER BY n LIMIT 2 OFFSET 1; -- n:Int32 => 2;3
SELECT n FROM (VALUES (1),(2)) v(n) LIMIT 0; -- n:Int32 => empty
SELECT n FROM (VALUES (1),(NULL),(2)) v(n) ORDER BY n DESC NULLS FIRST; -- n:Int32 => NULL;2;1

-- Stored relations, subqueries, joins and views
CREATE TABLE lookup_rows(id INT PRIMARY KEY, label TEXT); -- OK
INSERT INTO lookup_rows VALUES (1,'one'),(2,'two'),(4,'four'); -- 3
SELECT v.id,t.label FROM (VALUES (2),(1),(4)) v(id) JOIN lookup_rows t ON v.id=t.id ORDER BY v.id; -- id:Int32,label:String => 1,one;2,two;4,four
SELECT v.id,t.label FROM (VALUES (2),(3),(1),(NULL)) v(id) LEFT JOIN lookup_rows t ON v.id=t.id ORDER BY v.id NULLS LAST; -- id:Int32,label:String => 1,one;2,two;3,NULL;NULL,NULL
SELECT t.id,v.tag FROM lookup_rows t LEFT JOIN (VALUES (1,'a'),(1,'b'),(4,'c')) v(id,tag) ON v.id=t.id ORDER BY t.id,v.tag; -- id:Int32,tag:String => 1,a;1,b;2,NULL;4,c
SELECT * FROM (VALUES (1),(2)) v(id) JOIN lookup_rows t USING(id) ORDER BY id; -- id:Int32,label:String => 1,one;2,two
SELECT * FROM lookup_rows t JOIN (VALUES (1),(2)) v(id) USING(id) ORDER BY id; -- id:Int32,label:String => 1,one;2,two
SELECT * FROM (VALUES (1),(4),(NULL)) v(id) CROSS JOIN (VALUES ('a'),('b')) w(s) ORDER BY id NULLS LAST,s; -- id:Int32,s:String => 1,a;1,b;4,a;4,b;NULL,a;NULL,b
SELECT * FROM (VALUES (1),(2),(3)) a(n) LEFT JOIN (VALUES (1),(3)) b(k) ON a.n=b.k ORDER BY n; -- n:Int32,k:Int32 => 1,1;2,NULL;3,3
SELECT * FROM (VALUES (1),(2),(3)) a(n) RIGHT JOIN (VALUES (1),(4)) b(k) ON a.n=b.k ORDER BY k; -- n:Int32,k:Int32 => 1,1;NULL,4
SELECT * FROM (VALUES (1),(2)) a(n), (VALUES ('a'),('b')) b(s) ORDER BY n,s; -- n:Int32,s:String => 1,a;1,b;2,a;2,b
SELECT * FROM (VALUES (1),(2),(3)) a(id) JOIN (VALUES (1,TRUE),(3,FALSE)) b(id,ok) USING(id) ORDER BY id; -- id:Int32,ok:Boolean => 1,true;3,false
SELECT * FROM (VALUES (1),(2)) t(n), LATERAL (VALUES (t.n),(0)) v(i) ORDER BY n,i; -- n:Int32,i:Int32 => 1,0;1,1;2,0;2,2
SELECT t.id,v.label FROM lookup_rows t CROSS JOIN LATERAL (VALUES (t.label),('x')) v(label) ORDER BY t.id,v.label; -- id:Int32,label:String => 1,one;1,x;2,two;2,x;4,four;4,x
SELECT * FROM (SELECT column1 FROM (VALUES ('x'),('y')) v) s ORDER BY column1; -- column1:String => x;y
SELECT id FROM lookup_rows WHERE id IN (SELECT n FROM (VALUES (1),(4),(8)) q(n)) ORDER BY id; -- id:Int32 => 1;4
SELECT t.id FROM lookup_rows t WHERE EXISTS (SELECT n FROM (VALUES (2),(4)) v(n) WHERE n=t.id) ORDER BY t.id; -- id:Int32 => 2;4
SELECT (SELECT MAX(n) FROM (VALUES (1),(2),(3)) v(n)) AS peak; -- peak:Int32 => 3
SELECT * FROM (VALUES ((SELECT MAX(id) FROM lookup_rows)),(NULL)) v(n); -- n:Int32 => 4;NULL
SELECT * FROM (VALUES ((SELECT label FROM lookup_rows WHERE id=1)),('unknown')) v(label); -- label:String => one;unknown
SELECT n FROM (VALUES (1),(2)) v(n) UNION SELECT m FROM (VALUES (2),(3)) w(m) ORDER BY n; -- n:Int32 => 1;2;3
WITH q AS (SELECT * FROM (VALUES (2),(1),(NULL)) v(n)) SELECT n FROM q ORDER BY n NULLS LAST; -- n:Int32 => 1;2;NULL
CREATE VIEW fixed_rows AS SELECT * FROM (VALUES (1,'one'),(2,'two'),(3,NULL)) v(id,label); -- OK
SELECT * FROM fixed_rows ORDER BY id; -- id:Int32,label:String => 1,one;2,two;3,NULL
SELECT t.id FROM lookup_rows t JOIN fixed_rows v ON t.id=v.id ORDER BY t.id; -- id:Int32 => 1;2
CREATE VIEW counts AS SELECT * FROM (VALUES (1,0.5),(2,1)); -- OK
SELECT column1,column2 FROM counts ORDER BY column1; -- column1:Int32,column2:Decimal => 1,0.5;2,1
SELECT * FROM (VALUES (TRUE),(1)) v; -- 42804 CS02080
SELECT * FROM (VALUES (CAST('x' AS TEXT)),(1)) v; -- 42804 CS02080
SELECT * FROM (VALUES (1),('not a number')) v; -- 22P02 CS02022
SELECT * FROM (VALUES (1)) v(a,b); -- 42P10 CS05013
SELECT t.id FROM lookup_rows t, (VALUES (t.id)) v(id); -- 42P01 CS01073
SELECT * FROM (VALUES ((SELECT 1)),((SELECT 2))) v; -- column1:Int32 => 1;2
