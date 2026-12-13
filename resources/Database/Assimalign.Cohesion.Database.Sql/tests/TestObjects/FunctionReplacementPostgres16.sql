-- PostgreSQL 16.0 (REL_16_0) expected results from CREATE FUNCTION and pg_proc.c.
-- Replay in an empty database with autocommit. Run psql -X -A -t -F, -P null=NULL -f <file>.
-- Each comment holds an outcome. OK denotes command success. Errors give SQLSTATE and the local code.
-- Query columns use commas. pg_proc reports i/s/v for volatility and t/f for strictness.
CREATE FUNCTION adjust(n INT) RETURNS INT LANGUAGE SQL IMMUTABLE STRICT RETURN n * 2 + 1; -- OK
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT STRICT IMMUTABLE LANGUAGE SQL RETURN p; -- OK
CREATE VIEW revisions AS SELECT revise(CAST(-2 AS INT)) AS negative_arg, revise(NULL) AS null_arg; -- OK

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL RETURN COALESCE(p, 8) + 11; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 9,19,16,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STABLE STRICT BEGIN ATOMIC RETURN COALESCE(p, 8) + 12; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 10,NULL,17,s,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE LANGUAGE SQL CALLED ON NULL INPUT RETURN COALESCE(p, 8) + 13; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 11,21,18,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql VOLATILE BEGIN ATOMIC RETURN COALESCE(p, 8) + 14; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 12,22,19,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE sql STRICT RETURN COALESCE(p, 8) + 15; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 13,NULL,20,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE sql BEGIN ATOMIC RETURN COALESCE(p, 8) + 16; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 14,24,21,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE RETURN COALESCE(p, 8) + 17; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 15,25,22,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT VOLATILE STRICT BEGIN ATOMIC RETURN COALESCE(p, 8) + 18; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 16,NULL,23,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT RETURN COALESCE(p, 8) + 19; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 17,27,24,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE SQL STABLE BEGIN ATOMIC RETURN COALESCE(p, 8) + 20; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 18,28,25,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT IMMUTABLE RETURN COALESCE(p, 8) + 21; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 19,NULL,26,i,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE SQL BEGIN ATOMIC RETURN COALESCE(p, 8) + 22; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 20,30,27,v,f
SELECT negative_arg,null_arg FROM revisions; -- 20,30
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 22 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 22; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- 20,30,27

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql STABLE STRICT RETURN COALESCE(p, 4) * 23; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -46,NULL,115,s,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE sql CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(p, 4) * 24; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -48,96,120,i,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER LANGUAGE sql VOLATILE RETURN COALESCE(p, 4) * 25; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -50,100,125,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT STRICT BEGIN ATOMIC RETURN COALESCE(p, 4) * 26; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -52,NULL,130,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT STABLE RETURN COALESCE(p, 4) * 27; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -54,108,135,s,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE BEGIN ATOMIC RETURN COALESCE(p, 4) * 28; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -56,112,140,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL VOLATILE STRICT RETURN COALESCE(p, 4) * 29; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -58,NULL,145,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE SQL CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(p, 4) * 30; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -60,120,150,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL STABLE RETURN COALESCE(p, 4) * 31; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -62,124,155,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT IMMUTABLE BEGIN ATOMIC RETURN COALESCE(p, 4) * 32; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -64,NULL,160,i,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE SQL RETURN COALESCE(p, 4) * 33; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -66,132,165,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL BEGIN ATOMIC RETURN COALESCE(p, 4) * 34; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -68,136,170,v,f
SELECT negative_arg,null_arg FROM revisions; -- -68,136
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 34 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 34; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- -68,136,170

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER IMMUTABLE CALLED ON NULL INPUT RETURN CASE WHEN p IS NULL THEN 35 ELSE 3 - p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,35,-2,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT VOLATILE BEGIN ATOMIC RETURN CASE WHEN p IS NULL THEN 36 ELSE 3 - p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,36,-2,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT STRICT RETURN CASE WHEN p IS NULL THEN 37 ELSE 3 - p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,NULL,-2,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE SQL BEGIN ATOMIC RETURN CASE WHEN p IS NULL THEN 38 ELSE 3 - p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,38,-2,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE SQL RETURN CASE WHEN p IS NULL THEN 39 ELSE 3 - p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,39,-2,i,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER LANGUAGE SQL VOLATILE STRICT BEGIN ATOMIC RETURN CASE WHEN p IS NULL THEN 40 ELSE 3 - p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,NULL,-2,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL CALLED ON NULL INPUT RETURN CASE WHEN p IS NULL THEN 41 ELSE 3 - p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,41,-2,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STABLE BEGIN ATOMIC RETURN CASE WHEN p IS NULL THEN 42 ELSE 3 - p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,42,-2,s,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL STRICT IMMUTABLE RETURN CASE WHEN p IS NULL THEN 43 ELSE 3 - p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,NULL,-2,i,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE sql BEGIN ATOMIC RETURN CASE WHEN p IS NULL THEN 44 ELSE 3 - p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,44,-2,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE sql RETURN CASE WHEN p IS NULL THEN 45 ELSE 3 - p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,45,-2,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE sql STABLE STRICT BEGIN ATOMIC RETURN CASE WHEN p IS NULL THEN 46 ELSE 3 - p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 5,NULL,-2,s,t
SELECT negative_arg,null_arg FROM revisions; -- 5,NULL
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 46 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 46; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- 5,NULL,-2

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL VOLATILE RETURN COALESCE(p * p, 3) - 47; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -43,-44,-22,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT BEGIN ATOMIC RETURN COALESCE(p * p, 3) - 48; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -44,NULL,-23,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE SQL RETURN COALESCE(p * p, 3) - 49; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -45,-46,-24,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER IMMUTABLE LANGUAGE SQL BEGIN ATOMIC RETURN COALESCE(p * p, 3) - 50; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -46,-47,-25,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL VOLATILE STRICT RETURN COALESCE(p * p, 3) - 51; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -47,NULL,-26,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(p * p, 3) - 52; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -48,-49,-27,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql STABLE RETURN COALESCE(p * p, 3) - 53; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -49,-50,-28,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql STRICT IMMUTABLE BEGIN ATOMIC RETURN COALESCE(p * p, 3) - 54; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -50,NULL,-29,i,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER CALLED ON NULL INPUT VOLATILE LANGUAGE sql RETURN COALESCE(p * p, 3) - 55; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -51,-52,-30,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT BEGIN ATOMIC RETURN COALESCE(p * p, 3) - 56; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -52,-53,-31,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT STABLE STRICT RETURN COALESCE(p * p, 3) - 57; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -53,NULL,-32,s,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(p * p, 3) - 58; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -54,-55,-33,i,f
SELECT negative_arg,null_arg FROM revisions; -- -54,-55
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL IMMUTABLE RETURN CAST(p + 58 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 58; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- -54,-55,-33

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT RETURN CASE WHEN p < 0 THEN p - 59 ELSE COALESCE(p, 1) + 59 END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -61,NULL,64,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER CALLED ON NULL INPUT STABLE LANGUAGE SQL BEGIN ATOMIC RETURN CASE WHEN p < 0 THEN p - 60 ELSE COALESCE(p, 1) + 60 END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -62,61,65,s,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE LANGUAGE SQL RETURN CASE WHEN p < 0 THEN p - 61 ELSE COALESCE(p, 1) + 61 END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -63,62,66,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql VOLATILE STRICT BEGIN ATOMIC RETURN CASE WHEN p < 0 THEN p - 62 ELSE COALESCE(p, 1) + 62 END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -64,NULL,67,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql CALLED ON NULL INPUT RETURN CASE WHEN p < 0 THEN p - 63 ELSE COALESCE(p, 1) + 63 END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -65,64,68,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE sql STABLE BEGIN ATOMIC RETURN CASE WHEN p < 0 THEN p - 64 ELSE COALESCE(p, 1) + 64 END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -66,65,69,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER STRICT IMMUTABLE RETURN CASE WHEN p < 0 THEN p - 65 ELSE COALESCE(p, 1) + 65 END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -67,NULL,70,i,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT VOLATILE BEGIN ATOMIC RETURN CASE WHEN p < 0 THEN p - 66 ELSE COALESCE(p, 1) + 66 END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -68,67,71,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT RETURN CASE WHEN p < 0 THEN p - 67 ELSE COALESCE(p, 1) + 67 END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -69,68,72,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STABLE STRICT BEGIN ATOMIC RETURN CASE WHEN p < 0 THEN p - 68 ELSE COALESCE(p, 1) + 68 END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -70,NULL,73,s,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE SQL CALLED ON NULL INPUT RETURN CASE WHEN p < 0 THEN p - 69 ELSE COALESCE(p, 1) + 69 END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -71,70,74,i,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER LANGUAGE SQL VOLATILE BEGIN ATOMIC RETURN CASE WHEN p < 0 THEN p - 70 ELSE COALESCE(p, 1) + 70 END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -72,71,75,v,f
SELECT negative_arg,null_arg FROM revisions; -- -72,71
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 70 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 70; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- -72,71,75

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE sql RETURN COALESCE(adjust(p), 71); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,71,11,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE sql BEGIN ATOMIC RETURN COALESCE(adjust(p), 72); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,72,11,i,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE sql VOLATILE STRICT RETURN COALESCE(adjust(p), 73); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,NULL,11,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(adjust(p), 74); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,74,11,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER STABLE RETURN COALESCE(adjust(p), 75); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,75,11,s,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT STRICT IMMUTABLE BEGIN ATOMIC RETURN COALESCE(adjust(p), 76); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,NULL,11,i,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE SQL RETURN COALESCE(adjust(p), 77); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,77,11,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL BEGIN ATOMIC RETURN COALESCE(adjust(p), 78); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,78,11,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL STABLE STRICT RETURN COALESCE(adjust(p), 79); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,NULL,11,s,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER IMMUTABLE LANGUAGE SQL CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(adjust(p), 80); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,80,11,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL VOLATILE RETURN COALESCE(adjust(p), 81); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,81,11,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL STRICT BEGIN ATOMIC RETURN COALESCE(adjust(p), 82); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -3,NULL,11,v,t
SELECT negative_arg,null_arg FROM revisions; -- -3,NULL
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 82 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 82; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- -3,NULL,11

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE RETURN adjust(CAST(COALESCE(p, 0) + 83 AS INT)); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 163,167,177,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT VOLATILE STRICT BEGIN ATOMIC RETURN adjust(CAST(COALESCE(p, 0) + 84 AS INT)); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 165,NULL,179,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER CALLED ON NULL INPUT RETURN adjust(CAST(COALESCE(p, 0) + 85 AS INT)); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 167,171,181,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STABLE BEGIN ATOMIC RETURN adjust(CAST(COALESCE(p, 0) + 86 AS INT)); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 169,173,183,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT IMMUTABLE RETURN adjust(CAST(COALESCE(p, 0) + 87 AS INT)); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 171,NULL,185,i,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE SQL BEGIN ATOMIC RETURN adjust(CAST(COALESCE(p, 0) + 88 AS INT)); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 173,177,187,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL RETURN adjust(CAST(COALESCE(p, 0) + 89 AS INT)); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 175,179,189,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE SQL STABLE STRICT BEGIN ATOMIC RETURN adjust(CAST(COALESCE(p, 0) + 90 AS INT)); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 177,NULL,191,s,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE LANGUAGE SQL CALLED ON NULL INPUT RETURN adjust(CAST(COALESCE(p, 0) + 91 AS INT)); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 179,183,193,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql VOLATILE BEGIN ATOMIC RETURN adjust(CAST(COALESCE(p, 0) + 92 AS INT)); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 181,185,195,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql STRICT RETURN adjust(CAST(COALESCE(p, 0) + 93 AS INT)); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 183,NULL,197,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE sql BEGIN ATOMIC RETURN adjust(CAST(COALESCE(p, 0) + 94 AS INT)); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 185,189,199,s,f
SELECT negative_arg,null_arg FROM revisions; -- 185,189
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 94 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 94; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- 185,189,199

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE SQL VOLATILE STRICT RETURN COALESCE(NULLIF(p, 5), 95); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,95,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(NULLIF(p, 5), 96); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,96,96,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL STABLE RETURN COALESCE(NULLIF(p, 5), 97); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,97,97,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT IMMUTABLE BEGIN ATOMIC RETURN COALESCE(NULLIF(p, 5), 98); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,98,i,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE SQL RETURN COALESCE(NULLIF(p, 5), 99); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,99,99,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER LANGUAGE SQL BEGIN ATOMIC RETURN COALESCE(NULLIF(p, 5), 100); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,100,100,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql STABLE STRICT RETURN COALESCE(NULLIF(p, 5), 101); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,101,s,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE sql CALLED ON NULL INPUT BEGIN ATOMIC RETURN COALESCE(NULLIF(p, 5), 102); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,102,102,i,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE sql VOLATILE RETURN COALESCE(NULLIF(p, 5), 103); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,103,103,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT STRICT BEGIN ATOMIC RETURN COALESCE(NULLIF(p, 5), 104); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,104,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER CALLED ON NULL INPUT STABLE RETURN COALESCE(NULLIF(p, 5), 105); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,105,105,s,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE BEGIN ATOMIC RETURN COALESCE(NULLIF(p, 5), 106); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,106,106,i,f
SELECT negative_arg,null_arg FROM revisions; -- -2,106
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL IMMUTABLE RETURN CAST(p + 106 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 106; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- -2,106,106

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL CALLED ON NULL INPUT RETURN CASE WHEN p = 5 THEN 107 WHEN p IS NULL THEN 7 ELSE p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,107,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STABLE BEGIN ATOMIC RETURN CASE WHEN p = 5 THEN 108 WHEN p IS NULL THEN 7 ELSE p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,108,s,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL STRICT IMMUTABLE RETURN CASE WHEN p = 5 THEN 109 WHEN p IS NULL THEN 7 ELSE p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,109,i,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER CALLED ON NULL INPUT VOLATILE LANGUAGE sql BEGIN ATOMIC RETURN CASE WHEN p = 5 THEN 110 WHEN p IS NULL THEN 7 ELSE p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,110,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql RETURN CASE WHEN p = 5 THEN 111 WHEN p IS NULL THEN 7 ELSE p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,111,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE sql STABLE STRICT BEGIN ATOMIC RETURN CASE WHEN p = 5 THEN 112 WHEN p IS NULL THEN 7 ELSE p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,112,s,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE CALLED ON NULL INPUT RETURN CASE WHEN p = 5 THEN 113 WHEN p IS NULL THEN 7 ELSE p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,113,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT VOLATILE BEGIN ATOMIC RETURN CASE WHEN p = 5 THEN 114 WHEN p IS NULL THEN 7 ELSE p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,114,v,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER STRICT RETURN CASE WHEN p = 5 THEN 115 WHEN p IS NULL THEN 7 ELSE p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,115,v,t
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE SQL BEGIN ATOMIC RETURN CASE WHEN p = 5 THEN 116 WHEN p IS NULL THEN 7 ELSE p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,116,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE SQL RETURN CASE WHEN p = 5 THEN 117 WHEN p IS NULL THEN 7 ELSE p END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,7,117,i,f
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT LANGUAGE SQL VOLATILE STRICT BEGIN ATOMIC RETURN CASE WHEN p = 5 THEN 118 WHEN p IS NULL THEN 7 ELSE p END; END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- -2,NULL,118,v,t
SELECT negative_arg,null_arg FROM revisions; -- -2,NULL
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 118 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 118; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- -2,NULL,118

CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE sql STABLE RETURN CAST(119 - COALESCE(p, 2) AS INTEGER); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 121,117,114,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE sql STRICT IMMUTABLE BEGIN ATOMIC RETURN CAST(120 - COALESCE(p, 2) AS INTEGER); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 122,NULL,115,i,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT VOLATILE LANGUAGE sql RETURN CAST(121 - COALESCE(p, 2) AS INTEGER); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 123,119,116,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT BEGIN ATOMIC RETURN CAST(122 - COALESCE(p, 2) AS INTEGER); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 124,120,117,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT STABLE STRICT RETURN CAST(123 - COALESCE(p, 2) AS INTEGER); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 125,NULL,118,s,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT IMMUTABLE CALLED ON NULL INPUT BEGIN ATOMIC RETURN CAST(124 - COALESCE(p, 2) AS INTEGER); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 126,122,119,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INTEGER LANGUAGE SQL VOLATILE RETURN CAST(125 - COALESCE(p, 2) AS INTEGER); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 127,123,120,v,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL STRICT BEGIN ATOMIC RETURN CAST(126 - COALESCE(p, 2) AS INTEGER); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 128,NULL,121,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INT CALLED ON NULL INPUT STABLE LANGUAGE SQL RETURN CAST(127 - COALESCE(p, 2) AS INTEGER); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 129,125,122,s,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT IMMUTABLE LANGUAGE SQL BEGIN ATOMIC RETURN CAST(128 - COALESCE(p, 2) AS INTEGER); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 130,126,123,i,f
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS INT LANGUAGE SQL VOLATILE STRICT RETURN CAST(129 - COALESCE(p, 2) AS INTEGER); -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 131,NULL,124,v,t
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER LANGUAGE SQL CALLED ON NULL INPUT BEGIN ATOMIC RETURN CAST(130 - COALESCE(p, 2) AS INTEGER); END; -- OK
SELECT revise(CAST(-2 AS INT)),revise(NULL),revise(5),provolatile,proisstrict FROM pg_proc WHERE proname='revise'; -- 132,128,125,v,f
SELECT negative_arg,null_arg FROM revisions; -- 132,128
CREATE OR REPLACE FUNCTION revise(p INT) RETURNS BIGINT LANGUAGE SQL RETURN CAST(p + 130 AS BIGINT); -- 42P13 CS03304
CREATE OR REPLACE FUNCTION revise(q INTEGER) RETURNS INT LANGUAGE SQL RETURN q + 130; -- 42P13 CS03305
SELECT negative_arg,null_arg,revise(5) FROM revisions; -- 132,128,125

-- A different storage signature creates another overload and preserves the view's original target.
CREATE OR REPLACE FUNCTION revise(p BIGINT) RETURNS BIGINT LANGUAGE SQL STABLE RETURN p + 900; -- OK
SELECT revise(CAST(1 AS BIGINT)),revise(CAST(1 AS INTEGER)) FROM revisions; -- 901,129
CREATE OR REPLACE FUNCTION revise(p INTEGER) RETURNS INTEGER STRICT STABLE LANGUAGE SQL RETURN p + 6; -- OK
SELECT revise(CAST(1 AS BIGINT)),revise(CAST(1 AS INTEGER)),negative_arg,null_arg FROM revisions; -- 901,7,4,NULL
CREATE OR REPLACE FUNCTION revise(p BIGINT) RETURNS BIGINT LANGUAGE SQL IMMUTABLE RETURN p - 900; -- OK
SELECT revise(CAST(1 AS BIGINT)),revise(CAST(1 AS INTEGER)),negative_arg,null_arg FROM revisions; -- -899,7,4,NULL
CREATE OR REPLACE FUNCTION revise(p INT,q INT) RETURNS INT STRICT RETURN p + q; -- OK
SELECT revise(1,2),revise(CAST(1 AS INT)),revise(NULL,2); -- 3,7,NULL
CREATE OR REPLACE FUNCTION revise(q INT,p INT) RETURNS INT RETURN p - q; -- 42P13 CS03305
CREATE OR REPLACE FUNCTION revise(p INT,s INT) RETURNS INT RETURN p - s; -- 42P13 CS03305
SELECT revise(1,2),revise(CAST(1 AS INT)),revise(NULL,2); -- 3,7,NULL
CREATE OR REPLACE FUNCTION revise(p INT,q INT) RETURNS INT LANGUAGE SQL RETURN COALESCE(p, 10) - q; -- OK
SELECT revise(1,2),revise(CAST(1 AS INT)),revise(NULL,2); -- -1,7,8
CREATE OR REPLACE FUNCTION revise() RETURNS INT LANGUAGE SQL IMMUTABLE RETURN 4; -- OK
SELECT revise(),revise(CAST(1 AS INT)),revise(1,2),revise(CAST(1 AS BIGINT)); -- 4,7,-1,-899
CREATE OR REPLACE FUNCTION revise() RETURNS INTEGER LANGUAGE SQL BEGIN ATOMIC RETURN 6; END; -- OK
SELECT revise(),revise(CAST(1 AS INT)),revise(1,2),revise(CAST(1 AS BIGINT)); -- 6,7,-1,-899
