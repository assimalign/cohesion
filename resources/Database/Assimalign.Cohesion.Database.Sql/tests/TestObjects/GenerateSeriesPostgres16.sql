-- PostgreSQL 16.4 (PGlite, Emscripten). Run each script in its own empty database with autocommit.
-- Results show PostgreSQL field names and types mapped to DatabaseType, then rows separated by semicolons.
-- Errors give SQLSTATE and the expected engine diagnostic. Dates and timestamps use ISO spelling.

-- Step direction, endpoints, overflow and strict NULL handling
SELECT * FROM generate_series(1,4); -- generate_series:Int32 => 1;2;3;4
SELECT * FROM generate_series(0,0); -- generate_series:Int32 => 0
SELECT * FROM generate_series(4,2); -- generate_series:Int32 => empty
SELECT * FROM generate_series(-2,2); -- generate_series:Int32 => -2;-1;0;1;2
SELECT * FROM generate_series(1,5,2); -- generate_series:Int32 => 1;3;5
SELECT * FROM generate_series(1,6,2); -- generate_series:Int32 => 1;3;5
SELECT * FROM generate_series(1,1,-1); -- generate_series:Int32 => 1
SELECT * FROM generate_series(1,4,-1); -- generate_series:Int32 => empty
SELECT * FROM generate_series(4,1,-1); -- generate_series:Int32 => 4;3;2;1
SELECT * FROM generate_series(0,-5,-2); -- generate_series:Int32 => 0;-2;-4
SELECT * FROM generate_series(-2,-7,-2); -- generate_series:Int32 => -2;-4;-6
SELECT * FROM generate_series(-9,-1,3); -- generate_series:Int32 => -9;-6;-3
SELECT * FROM generate_series(-9,4,6); -- generate_series:Int32 => -9;-3;3
SELECT * FROM generate_series(6,-1,-3); -- generate_series:Int32 => 6;3;0
SELECT * FROM generate_series(1,2,10); -- generate_series:Int32 => 1
SELECT * FROM generate_series(NULL,1); -- generate_series:Int32 => empty
SELECT * FROM generate_series(1,NULL); -- generate_series:Int32 => empty
SELECT * FROM generate_series(1,2,NULL); -- generate_series:Int32 => empty
SELECT * FROM generate_series(1,NULL,0); -- generate_series:Int32 => empty
SELECT * FROM generate_series(6,4,0); -- 22023 CS02091
SELECT * FROM generate_series(1,4,0); -- 22023 CS02091
SELECT * FROM generate_series(CAST(1 AS BIGINT),4); -- generate_series:Int64 => 1;2;3;4
SELECT * FROM generate_series(CAST(0 AS BIGINT),0); -- generate_series:Int64 => 0
SELECT * FROM generate_series(CAST(4 AS BIGINT),2); -- generate_series:Int64 => empty
SELECT * FROM generate_series(CAST(-2 AS BIGINT),2); -- generate_series:Int64 => -2;-1;0;1;2
SELECT * FROM generate_series(CAST(1 AS BIGINT),5,2); -- generate_series:Int64 => 1;3;5
SELECT * FROM generate_series(CAST(1 AS BIGINT),6,2); -- generate_series:Int64 => 1;3;5
SELECT * FROM generate_series(CAST(1 AS BIGINT),1,-1); -- generate_series:Int64 => 1
SELECT * FROM generate_series(CAST(1 AS BIGINT),4,-1); -- generate_series:Int64 => empty
SELECT * FROM generate_series(CAST(4 AS BIGINT),1,-1); -- generate_series:Int64 => 4;3;2;1
SELECT * FROM generate_series(CAST(0 AS BIGINT),-5,-2); -- generate_series:Int64 => 0;-2;-4
SELECT * FROM generate_series(CAST(-2 AS BIGINT),-7,-2); -- generate_series:Int64 => -2;-4;-6
SELECT * FROM generate_series(CAST(-9 AS BIGINT),-1,3); -- generate_series:Int64 => -9;-6;-3
SELECT * FROM generate_series(CAST(-9 AS BIGINT),4,6); -- generate_series:Int64 => -9;-3;3
SELECT * FROM generate_series(CAST(6 AS BIGINT),-1,-3); -- generate_series:Int64 => 6;3;0
SELECT * FROM generate_series(CAST(1 AS BIGINT),2,10); -- generate_series:Int64 => 1
SELECT * FROM generate_series(CAST(NULL AS BIGINT),1); -- generate_series:Int64 => empty
SELECT * FROM generate_series(CAST(1 AS BIGINT),NULL); -- generate_series:Int64 => empty
SELECT * FROM generate_series(CAST(1 AS BIGINT),2,NULL); -- generate_series:Int64 => empty
SELECT * FROM generate_series(CAST(1 AS BIGINT),NULL,0); -- generate_series:Int64 => empty
SELECT * FROM generate_series(CAST(6 AS BIGINT),4,0); -- 22023 CS02091
SELECT * FROM generate_series(CAST(1 AS BIGINT),4,0); -- 22023 CS02091
SELECT * FROM generate_series(CAST(1 AS NUMERIC),4); -- generate_series:Decimal => 1;2;3;4
SELECT * FROM generate_series(CAST(0 AS NUMERIC),0); -- generate_series:Decimal => 0
SELECT * FROM generate_series(CAST(4 AS NUMERIC),2); -- generate_series:Decimal => empty
SELECT * FROM generate_series(CAST(-2 AS NUMERIC),2); -- generate_series:Decimal => -2;-1;0;1;2
SELECT * FROM generate_series(CAST(1 AS NUMERIC),5,2); -- generate_series:Decimal => 1;3;5
SELECT * FROM generate_series(CAST(1 AS NUMERIC),6,2); -- generate_series:Decimal => 1;3;5
SELECT * FROM generate_series(CAST(1 AS NUMERIC),1,-1); -- generate_series:Decimal => 1
SELECT * FROM generate_series(CAST(1 AS NUMERIC),4,-1); -- generate_series:Decimal => empty
SELECT * FROM generate_series(CAST(4 AS NUMERIC),1,-1); -- generate_series:Decimal => 4;3;2;1
SELECT * FROM generate_series(CAST(0 AS NUMERIC),-5,-2); -- generate_series:Decimal => 0;-2;-4
SELECT * FROM generate_series(CAST(-2 AS NUMERIC),-7,-2); -- generate_series:Decimal => -2;-4;-6
SELECT * FROM generate_series(CAST(-9 AS NUMERIC),-1,3); -- generate_series:Decimal => -9;-6;-3
SELECT * FROM generate_series(CAST(-9 AS NUMERIC),4,6); -- generate_series:Decimal => -9;-3;3
SELECT * FROM generate_series(CAST(6 AS NUMERIC),-1,-3); -- generate_series:Decimal => 6;3;0
SELECT * FROM generate_series(CAST(1 AS NUMERIC),2,10); -- generate_series:Decimal => 1
SELECT * FROM generate_series(CAST(NULL AS NUMERIC),1); -- generate_series:Decimal => empty
SELECT * FROM generate_series(CAST(1 AS NUMERIC),NULL); -- generate_series:Decimal => empty
SELECT * FROM generate_series(CAST(1 AS NUMERIC),2,NULL); -- generate_series:Decimal => empty
SELECT * FROM generate_series(CAST(1 AS NUMERIC),NULL,0); -- generate_series:Decimal => empty
SELECT * FROM generate_series(CAST(6 AS NUMERIC),4,0); -- 22023 CS02091
SELECT * FROM generate_series(CAST(1 AS NUMERIC),4,0); -- 22023 CS02091
SELECT * FROM generate_series(2147483645,2147483647); -- generate_series:Int32 => 2147483645;2147483646;2147483647
SELECT * FROM generate_series(-2147483646,-2147483648,-1); -- generate_series:Int32 => -2147483646;-2147483647;-2147483648
SELECT * FROM generate_series(2147483646,2147483647,3); -- generate_series:Int32 => 2147483646
SELECT * FROM generate_series(2147483646,2147483649); -- generate_series:Int64 => 2147483646;2147483647;2147483648;2147483649
SELECT * FROM generate_series(9223372036854775805,9223372036854775807); -- generate_series:Int64 => 9223372036854775805;9223372036854775806;9223372036854775807
SELECT * FROM generate_series(-9223372036854775806,-9223372036854775808,-1); -- generate_series:Int64 => -9223372036854775806;-9223372036854775807;-9223372036854775808
SELECT * FROM generate_series(9223372036854775806,9223372036854775807,5); -- generate_series:Int64 => 9223372036854775806
SELECT * FROM generate_series(1,5,CAST(2 AS BIGINT)); -- generate_series:Int64 => 1;3;5
SELECT * FROM generate_series(CAST(1 AS BIGINT),4.5,1); -- generate_series:Decimal => 1;2;3;4
SELECT * FROM generate_series(1.0,3.5); -- generate_series:Decimal => 1;2;3
SELECT * FROM generate_series(0,1,0.25); -- generate_series:Decimal => 0;0.25;0.5;0.75;1
SELECT * FROM generate_series(1.6,-1,-0.75); -- generate_series:Decimal => 1.6;0.85;0.1;-0.65
SELECT * FROM generate_series(0.00,0.04,0.01); -- generate_series:Decimal => 0;0.01;0.02;0.03;0.04
SELECT * FROM generate_series(-0.1,0.2,0.1); -- generate_series:Decimal => -0.1;0;0.1;0.2
SELECT * FROM generate_series(99999999999999999999.75,100000000000000000000.25,0.25); -- generate_series:Decimal => 99999999999999999999.75;100000000000000000000;100000000000000000000.25
SELECT * FROM generate_series(0,0.5,0.0); -- 22023 CS02091
SELECT * FROM generate_series(0.1,NULL,0.0); -- generate_series:Decimal => empty
SELECT * FROM generate_series(NULL,NULL); -- 42725 CS01095
SELECT * FROM generate_series(CAST(1 AS SMALLINT),CAST(2 AS SMALLINT)); -- 42725 CS01095
SELECT * FROM generate_series(CAST(1 AS SMALLINT),2); -- generate_series:Int32 => 1;2
SELECT * FROM generate_series(NULL,CAST(2 AS SMALLINT)); -- 42725 CS01095
SELECT * FROM generate_series(1); -- 42883 CS01095
SELECT * FROM generate_series(1,2,3,4); -- 42883 CS01095
SELECT * FROM generate_series(TRUE,FALSE); -- 42883 CS01095

-- Timestamp endpoints and day-time intervals
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '1 day'); -- generate_series:DateTime => 2024-02-28 12:00:00.000;2024-02-29 12:00:00.000;2024-03-01 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-03-01 12:00:00',TIMESTAMP '2024-02-28 12:00:00',INTERVAL '-1 day'); -- generate_series:DateTime => 2024-03-01 12:00:00.000;2024-02-29 12:00:00.000;2024-02-28 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '12 hours'); -- generate_series:DateTime => 2024-02-28 12:00:00.000;2024-02-29 00:00:00.000;2024-02-29 12:00:00.000;2024-03-01 00:00:00.000;2024-03-01 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-03-01 12:00:00',TIMESTAMP '2024-02-28 12:00:00',INTERVAL '-13 hours'); -- generate_series:DateTime => 2024-03-01 12:00:00.000;2024-02-29 23:00:00.000;2024-02-29 10:00:00.000;2024-02-28 21:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '-12 hours'); -- generate_series:DateTime => empty
SELECT * FROM generate_series(TIMESTAMP '2024-03-01 12:00:00',TIMESTAMP '2024-02-28 12:00:00',INTERVAL '1 day'); -- generate_series:DateTime => empty
SELECT * FROM generate_series(TIMESTAMP '2024-03-01 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '1 second'); -- generate_series:DateTime => 2024-03-01 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-03-01 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '-1 minute'); -- generate_series:DateTime => 2024-03-01 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '1 day 02:00:00'); -- generate_series:DateTime => 2024-02-28 12:00:00.000;2024-02-29 14:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '48 hours'); -- generate_series:DateTime => 2024-02-28 12:00:00.000;2024-03-01 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '3 days'); -- generate_series:DateTime => 2024-02-28 12:00:00.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',NULL,INTERVAL '0 seconds'); -- generate_series:DateTime => empty
SELECT * FROM generate_series(NULL,TIMESTAMP '2024-03-01 12:00:00',INTERVAL '1 day'); -- generate_series:DateTime => empty
SELECT * FROM generate_series(TIMESTAMP '2024-03-01 12:00:00',TIMESTAMP '2024-02-28 12:00:00',NULL); -- generate_series:DateTime => empty
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-03-01 12:00:00',INTERVAL '0 seconds'); -- 22023 CS02091
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-02-28 12:00:01',INTERVAL '0.25 second'); -- generate_series:DateTime => 2024-02-28 12:00:00.000;2024-02-28 12:00:00.250;2024-02-28 12:00:00.500;2024-02-28 12:00:00.750;2024-02-28 12:00:01.000
SELECT * FROM generate_series(TIMESTAMP '2024-02-28 12:00:00',TIMESTAMP '2024-02-28 11:59:59',INTERVAL '-0.5 second'); -- generate_series:DateTime => 2024-02-28 12:00:00.000;2024-02-28 11:59:59.500;2024-02-28 11:59:59.000

-- Aliases, ordinality, filters and derived queries
SELECT * FROM generate_series(2,5) s; -- s:Int32 => 2;3;4;5
SELECT * FROM generate_series(2,5) AS s(i); -- i:Int32 => 2;3;4;5
SELECT * FROM generate_series(1,2) WITH ORDINALITY; -- generate_series:Int32,ordinality:Int64 => 1,1;2,2
SELECT * FROM generate_series(3,1,-1) WITH ORDINALITY AS series; -- series:Int32,ordinality:Int64 => 3,1;2,2;1,3
SELECT * FROM generate_series(1,4,2) WITH ORDINALITY AS s(n); -- n:Int32,ordinality:Int64 => 1,1;3,2
SELECT * FROM generate_series(2,5) WITH ORDINALITY AS s(n,pos); -- n:Int32,pos:Int64 => 2,1;3,2;4,3;5,4
SELECT s.* FROM generate_series(1,2) WITH ORDINALITY s(n,pos); -- n:Int32,pos:Int64 => 1,1;2,2
SELECT * FROM generate_series(2.5,3.5,0.5) WITH ORDINALITY t; -- t:Decimal,ordinality:Int64 => 2.5,1;3,2;3.5,3
SELECT * FROM generate_series(2147483647,2147483649) WITH ORDINALITY AS t(n,rn); -- n:Int64,rn:Int64 => 2147483647,1;2147483648,2;2147483649,3
SELECT * FROM generate_series(TIMESTAMP '2024-12-31 12:00:00',TIMESTAMP '2025-01-02 12:00:00',INTERVAL '1 day') WITH ORDINALITY t(d); -- d:DateTime,ordinality:Int64 => 2024-12-31 12:00:00.000,1;2025-01-01 12:00:00.000,2;2025-01-02 12:00:00.000,3
SELECT * FROM generate_series(1,3) AS s(i INT); -- 42601 CS01093
SELECT * FROM generate_series(1,3) AS x(a,b); -- 42P10 CS05013
SELECT * FROM generate_series(1,3) WITH ORDINALITY AS x(a,a); -- a:Int32,a:Int64 => 1,1;2,2;3,3
SELECT * FROM ROWS FROM (generate_series(1,3)) WITH ORDINALITY AS x; -- x:Int32,ordinality:Int64 => 1,1;2,2;3,3
SELECT * FROM generate_series(NULL,2.0); -- generate_series:Decimal => empty
SELECT * FROM generate_series(1,'2'); -- generate_series:Int32 => 1;2
SELECT * FROM generate_series(1,3) WITH ORDINALITY AS s(i INT); -- 42601 CS01093
SELECT n,pos FROM generate_series(0,8,2) WITH ORDINALITY s(n,pos) WHERE n>2 ORDER BY pos DESC; -- n:Int32,pos:Int64 => 8,5;6,4;4,3
SELECT s.n FROM generate_series(6,1,-1) s(n) LIMIT 2 OFFSET 1; -- n:Int32 => 5;4
SELECT COUNT(*) AS total FROM generate_series(4,2); -- total:Int64 => 0
SELECT COUNT(*) AS total FROM generate_series(-5,5,2); -- total:Int64 => 6
SELECT MIN(n) AS lo,MAX(n) AS hi FROM generate_series(2,8,2) s(n); -- lo:Int32,hi:Int32 => 2,8
SELECT * FROM (SELECT n FROM generate_series(0,5) s(n) WHERE n<3) q ORDER BY n; -- n:Int32 => 0;1;2
SELECT (SELECT MAX(n) FROM generate_series(1,4) s(n)) AS n; -- n:Int32 => 4
SELECT * FROM LATERAL generate_series(1,2) s(n); -- n:Int32 => 1;2
SELECT * FROM generate_series(1,(SELECT CAST(3 AS INT))) s(n); -- n:Int32 => 1;2;3
CREATE VIEW odd_numbers AS SELECT * FROM generate_series(9,1,-2) WITH ORDINALITY AS g(n,idx); -- OK
SELECT n,idx FROM odd_numbers ORDER BY idx; -- n:Int32,idx:Int64 => 9,1;7,2;5,3;3,4;1,5

-- Implicit LATERAL, join types and rescans
SELECT * FROM (VALUES (1)) t(n), generate_series(1,t.n+1); -- n:Int32,generate_series:Int32 => 1,1;1,2
CREATE TABLE ranges(id INT PRIMARY KEY,n INT); -- OK
INSERT INTO ranges VALUES (1,2),(2,0),(3,NULL),(4,3),(5,2); -- 5
SELECT t.id,s.i FROM ranges t, generate_series(1,t.n) s(i) ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,1;1,2;4,1;4,2;4,3;5,1;5,2
SELECT t.id,s.i FROM ranges t INNER JOIN generate_series(1,t.n) s(i) ON TRUE ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,1;1,2;4,1;4,2;4,3;5,1;5,2
SELECT t.id,s.i FROM ranges t CROSS JOIN LATERAL generate_series(1,t.n) s(i) ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,1;1,2;4,1;4,2;4,3;5,1;5,2
SELECT t.id,s.i FROM ranges t LEFT JOIN generate_series(1,t.n) s(i) ON TRUE ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,1;1,2;2,NULL;3,NULL;4,1;4,2;4,3;5,1;5,2
SELECT t.id,s.i FROM ranges t LEFT JOIN generate_series(1,t.n) s(i) ON s.i>2 ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,NULL;2,NULL;3,NULL;4,3;5,NULL
SELECT t.id,s.i,s.pos FROM ranges t LEFT JOIN generate_series(n,1,-1) WITH ORDINALITY s(i,pos) ON TRUE ORDER BY t.id,s.pos; -- id:Int32,i:Int32,pos:Int64 => 1,2,1;1,1,2;2,NULL,NULL;3,NULL,NULL;4,3,1;4,2,2;4,1,3;5,2,1;5,1,2
SELECT t.id,s.i FROM ranges t, generate_series(t.id,t.n) s(i) ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,1;1,2
SELECT t.id,s.i FROM ranges t, generate_series(0,4,t.n) s(i); -- 22023 CS02091
SELECT t.id,s.i FROM ranges t RIGHT JOIN generate_series(1,t.n) s(i) ON TRUE; -- 42P10 CS01072
SELECT t.id,s.i FROM ranges t FULL JOIN generate_series(1,t.n) s(i) ON t.id=s.i; -- 42P10 CS01072
SELECT t.id,s.i FROM generate_series(1,t.n) s(i),ranges t; -- 42P01 CS01015
SELECT t.id,s.i FROM ranges t CROSS JOIN generate_series(1,2) s(i) ORDER BY t.id,s.i; -- id:Int32,i:Int32 => 1,1;1,2;2,1;2,2;3,1;3,2;4,1;4,2;5,1;5,2
SELECT t.id,s.i FROM ranges t RIGHT JOIN generate_series(4,7) s(i) ON t.id=s.i ORDER BY s.i; -- id:Int32,i:Int32 => 4,4;5,5;NULL,6;NULL,7
SELECT a.i,b.j FROM generate_series(1,3) a(i),generate_series(1,a.i) b(j) ORDER BY a.i,b.j; -- i:Int32,j:Int32 => 1,1;2,1;2,2;3,1;3,2;3,3
SELECT a.i,b.j FROM generate_series(1,3) a(i),generate_series(1,2) b(j) ORDER BY a.i,b.j; -- i:Int32,j:Int32 => 1,1;1,2;2,1;2,2;3,1;3,2
SELECT a.i,b.j FROM generate_series(1,3) a(i) LEFT JOIN generate_series(a.i,2) b(j) ON TRUE ORDER BY a.i,b.j; -- i:Int32,j:Int32 => 1,1;1,2;2,2;3,NULL
SELECT id,(SELECT COUNT(*) FROM generate_series(1,t.n)) AS total FROM ranges t ORDER BY id; -- id:Int32,total:Int64 => 1,2;2,0;3,0;4,3;5,2
SELECT id FROM ranges t WHERE EXISTS (SELECT * FROM generate_series(1,t.n)) ORDER BY id; -- id:Int32 => 1;4;5
SELECT * FROM generate_series(1, (SELECT 2)) s; -- s:Int32 => 1;2
SELECT * FROM generate_series(1, (SELECT 2+1)); -- generate_series:Int32 => 1;2;3
