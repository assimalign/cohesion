-- PostgreSQL 16.0 (REL_16_0) expected results from scalar subqueries and SQL functions.
-- Replay in an empty database with autocommit. Run psql -X -A -t -F, -P null=NULL -f <file>.
-- Comments give ordered rows (commas between columns, semicolons between rows), empty,
-- OK for DDL, affected row counts for DML, or SQLSTATE and the local diagnostic for errors.
CREATE TABLE rates(id INT PRIMARY KEY, amount INT); -- OK
INSERT INTO rates VALUES (1,10),(2,-4),(3,NULL),(4,7); -- 4
CREATE VIEW boosted AS SELECT id, amount + 1 AS adjusted FROM rates; -- OK
CREATE TABLE requests(seq INT PRIMARY KEY, lookup_key INT); -- OK
INSERT INTO requests VALUES (1,1),(2,2),(3,3),(4,4),(5,5),(6,NULL),(7,2); -- 7
CREATE TABLE choices(n INT PRIMARY KEY); -- OK
INSERT INTO choices VALUES (-4),(-1),(0),(1),(3),(7),(8),(10),(11); -- 9
CREATE TABLE sink(seq INT PRIMARY KEY, amount INT); -- OK
INSERT INTO sink VALUES (1,NULL),(2,NULL),(3,NULL),(4,NULL); -- 4
CREATE FUNCTION rate_at(needle INT) RETURNS INT STABLE LANGUAGE SQL RETURN (SELECT amount FROM rates WHERE id = needle); -- OK
CREATE FUNCTION rate_or_first(needle INT) RETURNS INT LANGUAGE SQL STABLE CALLED ON NULL INPUT RETURN (SELECT r.amount FROM rates r WHERE r.id = COALESCE(needle,1)); -- OK
CREATE FUNCTION rate_strict(needle INT) RETURNS INT STRICT LANGUAGE SQL STABLE BEGIN ATOMIC RETURN (SELECT amount FROM rates WHERE id = COALESCE(needle,1)); END; -- OK
CREATE FUNCTION via_view(needle INT) RETURNS INT STABLE RETURN (SELECT adjusted FROM boosted WHERE id = needle); -- OK
CREATE FUNCTION negative_rate(needle INT) RETURNS INT LANGUAGE SQL VOLATILE RETURN (SELECT amount FROM rates WHERE id = needle AND amount < 0); -- OK
CREATE FUNCTION best_so_far(needle INT) RETURNS INT LANGUAGE SQL STABLE RETURN (SELECT MAX(amount) FROM rates WHERE id <= needle); -- OK
CREATE FUNCTION next_rate(needle INT) RETURNS INT STABLE LANGUAGE SQL BEGIN ATOMIC RETURN (SELECT amount FROM rates WHERE id > needle ORDER BY id LIMIT 1); END; -- OK
CREATE FUNCTION joined_rate(needle INT) RETURNS INT LANGUAGE SQL STABLE RETURN (SELECT b.adjusted + r.amount FROM rates r JOIN boosted b ON b.id = r.id WHERE r.id = needle); -- OK
CREATE FUNCTION lookup_id(needle INT) RETURNS INT LANGUAGE SQL RETURN (SELECT id FROM rates WHERE amount = needle); -- OK
CREATE FUNCTION first_offset(needle INT) RETURNS INT STABLE STRICT LANGUAGE SQL RETURN (SELECT amount + needle FROM rates WHERE id = 1); -- OK
CREATE FUNCTION rate_default(needle INT) RETURNS INT LANGUAGE SQL STABLE RETURN COALESCE(rate_at(needle), -1); -- OK
CREATE FUNCTION rate_shift(needle INT, delta INT) RETURNS INT STABLE LANGUAGE SQL RETURN (SELECT amount + delta FROM rates WHERE id = needle); -- OK

SELECT rate_at(CAST(-4 AS INT)),rate_at(CAST(-1 AS INT)),rate_at(0),rate_at(1),rate_at(2),rate_at(3),rate_at(4),rate_at(5),rate_at(7),rate_at(10),rate_at(NULL); -- NULL,NULL,NULL,10,-4,NULL,7,NULL,NULL,NULL,NULL
SELECT seq,rate_at(lookup_key) FROM requests ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
SELECT seq FROM requests WHERE rate_at(lookup_key) < 0 ORDER BY seq; -- 2;7
SELECT seq FROM requests WHERE rate_at(lookup_key) IS NULL ORDER BY seq; -- 3;5;6
SELECT r.seq,b.n FROM requests r JOIN choices b ON rate_at(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;4,7;7,-4
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON rate_at(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
SELECT COUNT(rate_at(lookup_key)),MIN(rate_at(lookup_key)),MAX(rate_at(lookup_key)) FROM requests; -- 4,-4,10
CREATE OR REPLACE VIEW computed AS SELECT seq,rate_at(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
SELECT seq,rate_at(rate_at(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY rate_at(lookup_key) NULLS LAST,seq; -- 2;7;4;1;3;5;6
UPDATE sink SET amount = rate_at(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7
INSERT INTO sink VALUES (10,rate_at(NULL)),(11,rate_at(2)),(12,rate_at(5)),(13,rate_at(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 10 ORDER BY seq; -- 10,NULL;11,-4;12,NULL;13,NULL

SELECT rate_or_first(CAST(-4 AS INT)),rate_or_first(CAST(-1 AS INT)),rate_or_first(0),rate_or_first(1),rate_or_first(2),rate_or_first(3),rate_or_first(4),rate_or_first(5),rate_or_first(7),rate_or_first(10),rate_or_first(NULL); -- NULL,NULL,NULL,10,-4,NULL,7,NULL,NULL,NULL,10
SELECT seq,rate_or_first(lookup_key) FROM requests ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,10;7,-4
SELECT seq FROM requests WHERE rate_or_first(lookup_key) < 0 ORDER BY seq; -- 2;7
SELECT seq FROM requests WHERE rate_or_first(lookup_key) IS NULL ORDER BY seq; -- 3;5
SELECT r.seq,b.n FROM requests r JOIN choices b ON rate_or_first(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;4,7;6,10;7,-4
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON rate_or_first(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,10;7,-4
SELECT COUNT(rate_or_first(lookup_key)),MIN(rate_or_first(lookup_key)),MAX(rate_or_first(lookup_key)) FROM requests; -- 5,-4,10
CREATE OR REPLACE VIEW computed AS SELECT seq,rate_or_first(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,10;7,-4
SELECT seq,rate_or_first(rate_or_first(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,10;4,NULL;5,10;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY rate_or_first(lookup_key) NULLS LAST,seq; -- 2;7;4;1;6;3;5
UPDATE sink SET amount = rate_or_first(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7
INSERT INTO sink VALUES (20,rate_or_first(NULL)),(21,rate_or_first(2)),(22,rate_or_first(5)),(23,rate_or_first(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 20 ORDER BY seq; -- 20,10;21,-4;22,NULL;23,NULL

SELECT rate_strict(CAST(-4 AS INT)),rate_strict(CAST(-1 AS INT)),rate_strict(0),rate_strict(1),rate_strict(2),rate_strict(3),rate_strict(4),rate_strict(5),rate_strict(7),rate_strict(10),rate_strict(NULL); -- NULL,NULL,NULL,10,-4,NULL,7,NULL,NULL,NULL,NULL
SELECT seq,rate_strict(lookup_key) FROM requests ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
SELECT seq FROM requests WHERE rate_strict(lookup_key) < 0 ORDER BY seq; -- 2;7
SELECT seq FROM requests WHERE rate_strict(lookup_key) IS NULL ORDER BY seq; -- 3;5;6
SELECT r.seq,b.n FROM requests r JOIN choices b ON rate_strict(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;4,7;7,-4
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON rate_strict(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
SELECT COUNT(rate_strict(lookup_key)),MIN(rate_strict(lookup_key)),MAX(rate_strict(lookup_key)) FROM requests; -- 4,-4,10
CREATE OR REPLACE VIEW computed AS SELECT seq,rate_strict(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
SELECT seq,rate_strict(rate_strict(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY rate_strict(lookup_key) NULLS LAST,seq; -- 2;7;4;1;3;5;6
UPDATE sink SET amount = rate_strict(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7
INSERT INTO sink VALUES (30,rate_strict(NULL)),(31,rate_strict(2)),(32,rate_strict(5)),(33,rate_strict(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 30 ORDER BY seq; -- 30,NULL;31,-4;32,NULL;33,NULL

SELECT via_view(CAST(-4 AS INT)),via_view(CAST(-1 AS INT)),via_view(0),via_view(1),via_view(2),via_view(3),via_view(4),via_view(5),via_view(7),via_view(10),via_view(NULL); -- NULL,NULL,NULL,11,-3,NULL,8,NULL,NULL,NULL,NULL
SELECT seq,via_view(lookup_key) FROM requests ORDER BY seq; -- 1,11;2,-3;3,NULL;4,8;5,NULL;6,NULL;7,-3
SELECT seq FROM requests WHERE via_view(lookup_key) < 0 ORDER BY seq; -- 2;7
SELECT seq FROM requests WHERE via_view(lookup_key) IS NULL ORDER BY seq; -- 3;5;6
SELECT r.seq,b.n FROM requests r JOIN choices b ON via_view(r.lookup_key) = b.n ORDER BY r.seq; -- 1,11;4,8
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON via_view(r.lookup_key) = b.n ORDER BY r.seq; -- 1,11;2,NULL;3,NULL;4,8;5,NULL;6,NULL;7,NULL
SELECT COUNT(via_view(lookup_key)),MIN(via_view(lookup_key)),MAX(via_view(lookup_key)) FROM requests; -- 4,-3,11
CREATE OR REPLACE VIEW computed AS SELECT seq,via_view(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,11;2,-3;3,NULL;4,8;5,NULL;6,NULL;7,-3
SELECT seq,via_view(via_view(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY via_view(lookup_key) NULLS LAST,seq; -- 2;7;4;1;3;5;6
UPDATE sink SET amount = via_view(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,11;2,-3;3,NULL;4,8
INSERT INTO sink VALUES (40,via_view(NULL)),(41,via_view(2)),(42,via_view(5)),(43,via_view(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 40 ORDER BY seq; -- 40,NULL;41,-3;42,NULL;43,NULL

SELECT negative_rate(CAST(-4 AS INT)),negative_rate(CAST(-1 AS INT)),negative_rate(0),negative_rate(1),negative_rate(2),negative_rate(3),negative_rate(4),negative_rate(5),negative_rate(7),negative_rate(10),negative_rate(NULL); -- NULL,NULL,NULL,NULL,-4,NULL,NULL,NULL,NULL,NULL,NULL
SELECT seq,negative_rate(lookup_key) FROM requests ORDER BY seq; -- 1,NULL;2,-4;3,NULL;4,NULL;5,NULL;6,NULL;7,-4
SELECT seq FROM requests WHERE negative_rate(lookup_key) < 0 ORDER BY seq; -- 2;7
SELECT seq FROM requests WHERE negative_rate(lookup_key) IS NULL ORDER BY seq; -- 1;3;4;5;6
SELECT r.seq,b.n FROM requests r JOIN choices b ON negative_rate(r.lookup_key) = b.n ORDER BY r.seq; -- 2,-4;7,-4
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON negative_rate(r.lookup_key) = b.n ORDER BY r.seq; -- 1,NULL;2,-4;3,NULL;4,NULL;5,NULL;6,NULL;7,-4
SELECT COUNT(negative_rate(lookup_key)),MIN(negative_rate(lookup_key)),MAX(negative_rate(lookup_key)) FROM requests; -- 2,-4,-4
CREATE OR REPLACE VIEW computed AS SELECT seq,negative_rate(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,NULL;2,-4;3,NULL;4,NULL;5,NULL;6,NULL;7,-4
SELECT seq,negative_rate(negative_rate(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY negative_rate(lookup_key) NULLS LAST,seq; -- 2;7;1;3;4;5;6
UPDATE sink SET amount = negative_rate(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,NULL;2,-4;3,NULL;4,NULL
INSERT INTO sink VALUES (50,negative_rate(NULL)),(51,negative_rate(2)),(52,negative_rate(5)),(53,negative_rate(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 50 ORDER BY seq; -- 50,NULL;51,-4;52,NULL;53,NULL

SELECT best_so_far(CAST(-4 AS INT)),best_so_far(CAST(-1 AS INT)),best_so_far(0),best_so_far(1),best_so_far(2),best_so_far(3),best_so_far(4),best_so_far(5),best_so_far(7),best_so_far(10),best_so_far(NULL); -- NULL,NULL,NULL,10,10,10,10,10,10,10,NULL
SELECT seq,best_so_far(lookup_key) FROM requests ORDER BY seq; -- 1,10;2,10;3,10;4,10;5,10;6,NULL;7,10
SELECT seq FROM requests WHERE best_so_far(lookup_key) < 0 ORDER BY seq; -- empty
SELECT seq FROM requests WHERE best_so_far(lookup_key) IS NULL ORDER BY seq; -- 6
SELECT r.seq,b.n FROM requests r JOIN choices b ON best_so_far(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,10;3,10;4,10;5,10;7,10
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON best_so_far(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,10;3,10;4,10;5,10;6,NULL;7,10
SELECT COUNT(best_so_far(lookup_key)),MIN(best_so_far(lookup_key)),MAX(best_so_far(lookup_key)) FROM requests; -- 6,10,10
CREATE OR REPLACE VIEW computed AS SELECT seq,best_so_far(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,10;2,10;3,10;4,10;5,10;6,NULL;7,10
SELECT seq,best_so_far(best_so_far(lookup_key)) FROM requests ORDER BY seq; -- 1,10;2,10;3,10;4,10;5,10;6,NULL;7,10
SELECT seq FROM requests ORDER BY best_so_far(lookup_key) NULLS LAST,seq; -- 1;2;3;4;5;7;6
UPDATE sink SET amount = best_so_far(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,10;2,10;3,10;4,10
INSERT INTO sink VALUES (60,best_so_far(NULL)),(61,best_so_far(2)),(62,best_so_far(5)),(63,best_so_far(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 60 ORDER BY seq; -- 60,NULL;61,10;62,10;63,10

SELECT next_rate(CAST(-4 AS INT)),next_rate(CAST(-1 AS INT)),next_rate(0),next_rate(1),next_rate(2),next_rate(3),next_rate(4),next_rate(5),next_rate(7),next_rate(10),next_rate(NULL); -- 10,10,10,-4,NULL,7,NULL,NULL,NULL,NULL,NULL
SELECT seq,next_rate(lookup_key) FROM requests ORDER BY seq; -- 1,-4;2,NULL;3,7;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests WHERE next_rate(lookup_key) < 0 ORDER BY seq; -- 1
SELECT seq FROM requests WHERE next_rate(lookup_key) IS NULL ORDER BY seq; -- 2;4;5;6;7
SELECT r.seq,b.n FROM requests r JOIN choices b ON next_rate(r.lookup_key) = b.n ORDER BY r.seq; -- 1,-4;3,7
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON next_rate(r.lookup_key) = b.n ORDER BY r.seq; -- 1,-4;2,NULL;3,7;4,NULL;5,NULL;6,NULL;7,NULL
SELECT COUNT(next_rate(lookup_key)),MIN(next_rate(lookup_key)),MAX(next_rate(lookup_key)) FROM requests; -- 2,-4,7
CREATE OR REPLACE VIEW computed AS SELECT seq,next_rate(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,-4;2,NULL;3,7;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq,next_rate(next_rate(lookup_key)) FROM requests ORDER BY seq; -- 1,10;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY next_rate(lookup_key) NULLS LAST,seq; -- 1;3;2;4;5;6;7
UPDATE sink SET amount = next_rate(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,-4;2,NULL;3,7;4,NULL
INSERT INTO sink VALUES (70,next_rate(NULL)),(71,next_rate(2)),(72,next_rate(5)),(73,next_rate(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 70 ORDER BY seq; -- 70,NULL;71,NULL;72,NULL;73,NULL

SELECT joined_rate(CAST(-4 AS INT)),joined_rate(CAST(-1 AS INT)),joined_rate(0),joined_rate(1),joined_rate(2),joined_rate(3),joined_rate(4),joined_rate(5),joined_rate(7),joined_rate(10),joined_rate(NULL); -- NULL,NULL,NULL,21,-7,NULL,15,NULL,NULL,NULL,NULL
SELECT seq,joined_rate(lookup_key) FROM requests ORDER BY seq; -- 1,21;2,-7;3,NULL;4,15;5,NULL;6,NULL;7,-7
SELECT seq FROM requests WHERE joined_rate(lookup_key) < 0 ORDER BY seq; -- 2;7
SELECT seq FROM requests WHERE joined_rate(lookup_key) IS NULL ORDER BY seq; -- 3;5;6
SELECT r.seq,b.n FROM requests r JOIN choices b ON joined_rate(r.lookup_key) = b.n ORDER BY r.seq; -- empty
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON joined_rate(r.lookup_key) = b.n ORDER BY r.seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT COUNT(joined_rate(lookup_key)),MIN(joined_rate(lookup_key)),MAX(joined_rate(lookup_key)) FROM requests; -- 4,-7,21
CREATE OR REPLACE VIEW computed AS SELECT seq,joined_rate(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,21;2,-7;3,NULL;4,15;5,NULL;6,NULL;7,-7
SELECT seq,joined_rate(joined_rate(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY joined_rate(lookup_key) NULLS LAST,seq; -- 2;7;4;1;3;5;6
UPDATE sink SET amount = joined_rate(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,21;2,-7;3,NULL;4,15
INSERT INTO sink VALUES (80,joined_rate(NULL)),(81,joined_rate(2)),(82,joined_rate(5)),(83,joined_rate(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 80 ORDER BY seq; -- 80,NULL;81,-7;82,NULL;83,NULL

SELECT lookup_id(CAST(-4 AS INT)),lookup_id(CAST(-1 AS INT)),lookup_id(0),lookup_id(1),lookup_id(2),lookup_id(3),lookup_id(4),lookup_id(5),lookup_id(7),lookup_id(10),lookup_id(NULL); -- 2,NULL,NULL,NULL,NULL,NULL,NULL,NULL,4,1,NULL
SELECT seq,lookup_id(lookup_key) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests WHERE lookup_id(lookup_key) < 0 ORDER BY seq; -- empty
SELECT seq FROM requests WHERE lookup_id(lookup_key) IS NULL ORDER BY seq; -- 1;2;3;4;5;6;7
SELECT r.seq,b.n FROM requests r JOIN choices b ON lookup_id(r.lookup_key) = b.n ORDER BY r.seq; -- empty
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON lookup_id(r.lookup_key) = b.n ORDER BY r.seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT COUNT(lookup_id(lookup_key)),MIN(lookup_id(lookup_key)),MAX(lookup_id(lookup_key)) FROM requests; -- 0,NULL,NULL
CREATE OR REPLACE VIEW computed AS SELECT seq,lookup_id(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq,lookup_id(lookup_id(lookup_key)) FROM requests ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT seq FROM requests ORDER BY lookup_id(lookup_key) NULLS LAST,seq; -- 1;2;3;4;5;6;7
UPDATE sink SET amount = lookup_id(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,NULL;2,NULL;3,NULL;4,NULL
INSERT INTO sink VALUES (90,lookup_id(NULL)),(91,lookup_id(2)),(92,lookup_id(5)),(93,lookup_id(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 90 ORDER BY seq; -- 90,NULL;91,NULL;92,NULL;93,1

SELECT first_offset(CAST(-4 AS INT)),first_offset(CAST(-1 AS INT)),first_offset(0),first_offset(1),first_offset(2),first_offset(3),first_offset(4),first_offset(5),first_offset(7),first_offset(10),first_offset(NULL); -- 6,9,10,11,12,13,14,15,17,20,NULL
SELECT seq,first_offset(lookup_key) FROM requests ORDER BY seq; -- 1,11;2,12;3,13;4,14;5,15;6,NULL;7,12
SELECT seq FROM requests WHERE first_offset(lookup_key) < 0 ORDER BY seq; -- empty
SELECT seq FROM requests WHERE first_offset(lookup_key) IS NULL ORDER BY seq; -- 6
SELECT r.seq,b.n FROM requests r JOIN choices b ON first_offset(r.lookup_key) = b.n ORDER BY r.seq; -- 1,11
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON first_offset(r.lookup_key) = b.n ORDER BY r.seq; -- 1,11;2,NULL;3,NULL;4,NULL;5,NULL;6,NULL;7,NULL
SELECT COUNT(first_offset(lookup_key)),MIN(first_offset(lookup_key)),MAX(first_offset(lookup_key)) FROM requests; -- 6,11,15
CREATE OR REPLACE VIEW computed AS SELECT seq,first_offset(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,11;2,12;3,13;4,14;5,15;6,NULL;7,12
SELECT seq,first_offset(first_offset(lookup_key)) FROM requests ORDER BY seq; -- 1,21;2,22;3,23;4,24;5,25;6,NULL;7,22
SELECT seq FROM requests ORDER BY first_offset(lookup_key) NULLS LAST,seq; -- 1;2;7;3;4;5;6
UPDATE sink SET amount = first_offset(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,11;2,12;3,13;4,14
INSERT INTO sink VALUES (100,first_offset(NULL)),(101,first_offset(2)),(102,first_offset(5)),(103,first_offset(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 100 ORDER BY seq; -- 100,NULL;101,12;102,15;103,20

SELECT rate_default(CAST(-4 AS INT)),rate_default(CAST(-1 AS INT)),rate_default(0),rate_default(1),rate_default(2),rate_default(3),rate_default(4),rate_default(5),rate_default(7),rate_default(10),rate_default(NULL); -- -1,-1,-1,10,-4,-1,7,-1,-1,-1,-1
SELECT seq,rate_default(lookup_key) FROM requests ORDER BY seq; -- 1,10;2,-4;3,-1;4,7;5,-1;6,-1;7,-4
SELECT seq FROM requests WHERE rate_default(lookup_key) < 0 ORDER BY seq; -- 2;3;5;6;7
SELECT seq FROM requests WHERE rate_default(lookup_key) IS NULL ORDER BY seq; -- empty
SELECT r.seq,b.n FROM requests r JOIN choices b ON rate_default(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;3,-1;4,7;5,-1;6,-1;7,-4
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON rate_default(r.lookup_key) = b.n ORDER BY r.seq; -- 1,10;2,-4;3,-1;4,7;5,-1;6,-1;7,-4
SELECT COUNT(rate_default(lookup_key)),MIN(rate_default(lookup_key)),MAX(rate_default(lookup_key)) FROM requests; -- 7,-4,10
CREATE OR REPLACE VIEW computed AS SELECT seq,rate_default(lookup_key) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,10;2,-4;3,-1;4,7;5,-1;6,-1;7,-4
SELECT seq,rate_default(rate_default(lookup_key)) FROM requests ORDER BY seq; -- 1,-1;2,-1;3,-1;4,-1;5,-1;6,-1;7,-1
SELECT seq FROM requests ORDER BY rate_default(lookup_key) NULLS LAST,seq; -- 2;7;3;5;6;4;1
UPDATE sink SET amount = rate_default(seq) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,10;2,-4;3,-1;4,7
INSERT INTO sink VALUES (110,rate_default(NULL)),(111,rate_default(2)),(112,rate_default(5)),(113,rate_default(10)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 110 ORDER BY seq; -- 110,-1;111,-4;112,-1;113,-1

SELECT rate_shift(CAST(-4 AS INT),5),rate_shift(CAST(-1 AS INT),5),rate_shift(0,5),rate_shift(1,5),rate_shift(2,5),rate_shift(3,5),rate_shift(4,5),rate_shift(5,5),rate_shift(7,5),rate_shift(10,5),rate_shift(NULL,5); -- NULL,NULL,NULL,15,1,NULL,12,NULL,NULL,NULL,NULL
SELECT seq,rate_shift(lookup_key,5) FROM requests ORDER BY seq; -- 1,15;2,1;3,NULL;4,12;5,NULL;6,NULL;7,1
SELECT seq FROM requests WHERE rate_shift(lookup_key,5) < 0 ORDER BY seq; -- empty
SELECT seq FROM requests WHERE rate_shift(lookup_key,5) IS NULL ORDER BY seq; -- 3;5;6
SELECT r.seq,b.n FROM requests r JOIN choices b ON rate_shift(r.lookup_key,5) = b.n ORDER BY r.seq; -- 2,1;7,1
SELECT r.seq,b.n FROM requests r LEFT JOIN choices b ON rate_shift(r.lookup_key,5) = b.n ORDER BY r.seq; -- 1,NULL;2,1;3,NULL;4,NULL;5,NULL;6,NULL;7,1
SELECT COUNT(rate_shift(lookup_key,5)),MIN(rate_shift(lookup_key,5)),MAX(rate_shift(lookup_key,5)) FROM requests; -- 4,1,15
CREATE OR REPLACE VIEW computed AS SELECT seq,rate_shift(lookup_key,5) AS result_value FROM requests; -- OK
SELECT seq,result_value FROM computed ORDER BY seq; -- 1,15;2,1;3,NULL;4,12;5,NULL;6,NULL;7,1
SELECT seq,rate_shift(rate_shift(lookup_key,5),5) FROM requests ORDER BY seq; -- 1,NULL;2,15;3,NULL;4,NULL;5,NULL;6,NULL;7,15
SELECT seq FROM requests ORDER BY rate_shift(lookup_key,5) NULLS LAST,seq; -- 2;7;4;1;3;5;6
UPDATE sink SET amount = rate_shift(seq,5) WHERE seq <= 4; -- 4
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,15;2,1;3,NULL;4,12
INSERT INTO sink VALUES (120,rate_shift(NULL,5)),(121,rate_shift(2,5)),(122,rate_shift(5,5)),(123,rate_shift(10,5)); -- 4
SELECT seq,amount FROM sink WHERE seq >= 120 ORDER BY seq; -- 120,NULL;121,1;122,NULL;123,NULL

-- Scalar cardinality, including short circuits and failed multi-row writes.
CREATE FUNCTION many_rates(needle INT) RETURNS INT LANGUAGE SQL STABLE RETURN (SELECT amount FROM rates WHERE id >= needle); -- OK
CREATE FUNCTION strict_many(needle INT) RETURNS INT LANGUAGE SQL STABLE STRICT RETURN (SELECT amount FROM rates WHERE needle IS NULL OR id >= needle); -- OK
SELECT many_rates(5),many_rates(4),many_rates(NULL),strict_many(NULL); -- NULL,7,NULL,NULL
SELECT many_rates(3); -- 21000 CS02046
SELECT strict_many(1); -- 21000 CS02046
SELECT seq FROM requests WHERE many_rates(lookup_key) = 7; -- 21000 CS02046
SELECT r.seq FROM requests r JOIN choices b ON many_rates(r.lookup_key) = b.n; -- 21000 CS02046
SELECT CASE WHEN FALSE THEN many_rates(1) ELSE 8 END,COALESCE(9,many_rates(1)); -- 8,9
UPDATE sink SET amount = many_rates(CAST(5 - seq AS INT)) WHERE seq <= 4; -- 21000 CS02046
SELECT seq,amount FROM sink WHERE seq <= 4 ORDER BY seq; -- 1,15;2,1;3,NULL;4,12
INSERT INTO sink VALUES (500,many_rates(4)),(501,many_rates(3)); -- 21000 CS02046
SELECT seq,amount FROM sink WHERE seq >= 500; -- empty
CREATE VIEW errs AS SELECT many_rates(lookup_key) AS invalid_result FROM requests; -- OK
SELECT invalid_result FROM errs; -- 21000 CS02046

-- Every row reads the values from before the current statement, including the caller's earlier writes.
CREATE TABLE moving(id INT PRIMARY KEY,x INT); -- OK
INSERT INTO moving VALUES (1,10),(2,20),(3,30); -- 3
CREATE FUNCTION previous_x(needle INT) RETURNS INT LANGUAGE SQL STABLE RETURN (SELECT m.x FROM moving m WHERE m.id = CASE WHEN needle = 1 THEN 3 ELSE needle - 1 END); -- OK
CREATE FUNCTION at_x(needle INT) RETURNS INT LANGUAGE SQL STABLE RETURN (SELECT x FROM moving WHERE id = needle); -- OK
SELECT id,previous_x(id),at_x(id) FROM moving ORDER BY id; -- 1,30,10;2,10,20;3,20,30
UPDATE moving SET x = previous_x(id); -- 3
SELECT id,x FROM moving ORDER BY id; -- 1,30;2,10;3,20
INSERT INTO moving VALUES (4,at_x(3)),(5,at_x(4)),(6,at_x(5)); -- 3
SELECT id,x FROM moving ORDER BY id; -- 1,30;2,10;3,20;4,20;5,NULL;6,NULL
UPDATE moving SET x = 10 + COALESCE(at_x(1),0); -- 6
SELECT id,x FROM moving ORDER BY id; -- 1,40;2,40;3,40;4,40;5,40;6,40

-- Caller aliases and CTEs do not capture names inside an early-bound SQL body.
SELECT needle.id,rate_at(needle.id) FROM rates needle ORDER BY needle.id; -- 1,10;2,-4;3,NULL;4,7
WITH rates AS (SELECT CAST(1 AS INT) AS id,999 AS amount) SELECT amount,rate_at(id) FROM rates; -- 999,10
CREATE FUNCTION local_id(id INT) RETURNS INT STABLE LANGUAGE SQL RETURN (SELECT amount FROM rates WHERE id = 1); -- OK
SELECT local_id(3),local_id(NULL); -- 10,10
CREATE FUNCTION two_levels(needle INT) RETURNS INT STABLE LANGUAGE SQL RETURN (SELECT r.amount FROM rates r WHERE r.id = (SELECT b.id FROM boosted b WHERE b.id = needle)); -- OK
SELECT seq,two_levels(lookup_key) FROM requests ORDER BY seq; -- 1,10;2,-4;3,NULL;4,7;5,NULL;6,NULL;7,-4
CREATE FUNCTION peek_rate() RETURNS INT LANGUAGE SQL STABLE RETURN (SELECT amount FROM rates WHERE id = 1); -- OK
SELECT peek_rate(),rate_at(1),rate_default(1); -- 10,10,10
UPDATE rates SET amount = 12 WHERE id = 1; -- 1
SELECT peek_rate(),rate_at(1),rate_default(1); -- 12,12,12
CREATE OR REPLACE FUNCTION rate_at(needle INT) RETURNS INT STABLE LANGUAGE SQL RETURN (SELECT adjusted FROM boosted WHERE id = needle); -- OK
SELECT peek_rate(),rate_at(1),rate_default(1),rate_default(5); -- 12,13,13,-1
