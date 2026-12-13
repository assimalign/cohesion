SELECT * FROM cq ORDER BY id
SELECT label AS "Renamed Label", id AS "number" FROM cq ORDER BY id DESC
SELECT id AS x, id+1 AS x FROM cq ORDER BY id
(SELECT label FROM cq ORDER BY id LIMIT 4)
((SELECT 7 AS nesting))
SELECT 8 AS outer_col WHERE FALSE
SELECT a.seq, a.note FROM cq_view a ORDER BY seq
SELECT label FROM cq WHERE label IS NULL
SELECT label FROM cq WHERE id=11
SELECT id FROM cq ORDER BY id DESC LIMIT (SELECT COUNT(*) FROM cq WHERE grp=2)
SELECT id FROM cq ORDER BY id LIMIT (SELECT 2) OFFSET (SELECT 1)
SELECT id AS n FROM cq WHERE grp=1 UNION ALL SELECT id FROM cq WHERE grp=0 ORDER BY n
(SELECT id AS n FROM cq ORDER BY id DESC LIMIT 2) UNION ALL (SELECT id FROM cq ORDER BY id LIMIT 2) ORDER BY n
WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM q WHERE n<8) SELECT n FROM q ORDER BY n DESC
WITH q AS (SELECT id,label FROM cq WHERE grp=3), p AS (SELECT label FROM q) SELECT label FROM p
SELECT * FROM cq_types
SELECT j,jb,bytes,txt,fixed FROM cq_types
SELECT stamp AS ts, instant AS tz, clock AS tm, d AS day, span AS ago FROM cq_types
SELECT id+0 AS shifted, label FROM cq WHERE grp<=0 ORDER BY id DESC
SELECT COALESCE(label,'alternative 0') AS note, id FROM cq ORDER BY id LIMIT 1
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=0 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=0 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>0 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+0 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=0 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=0 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=2 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<0 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=0 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=0) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+0 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=0 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=0) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM q WHERE n<3) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=0 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=0) ORDER BY id DESC LIMIT 1
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 0)
SELECT CAST(grp AS TEXT) AS bucket, id>0 AS later FROM cq ORDER BY id DESC
SELECT id+1 AS shifted, label FROM cq WHERE grp<=1 ORDER BY id DESC
SELECT COALESCE(label,'alternative 1') AS note, id FROM cq ORDER BY id LIMIT 2
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=1 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=1 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>1 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+1 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=1 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=1 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=3 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<1 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=1 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=1) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+1 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=1 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=1) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM q WHERE n<4) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=1 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=1) ORDER BY id DESC LIMIT 2
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 1)
SELECT CAST(grp AS TEXT) AS bucket, id>1 AS later FROM cq ORDER BY id DESC
SELECT id+2 AS shifted, label FROM cq WHERE grp<=2 ORDER BY id DESC
SELECT COALESCE(label,'alternative 2') AS note, id FROM cq ORDER BY id LIMIT 3
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=2 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=2 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>2 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+2 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=2 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=2 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=4 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<2 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=2 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=2) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+2 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=2 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=2) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 2 UNION ALL SELECT n+1 FROM q WHERE n<5) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=2 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=2) ORDER BY id DESC LIMIT 3
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 2)
SELECT CAST(grp AS TEXT) AS bucket, id>2 AS later FROM cq ORDER BY id DESC
SELECT id+3 AS shifted, label FROM cq WHERE grp<=3 ORDER BY id DESC
SELECT COALESCE(label,'alternative 3') AS note, id FROM cq ORDER BY id LIMIT 4
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=3 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=3 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>3 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+3 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=3 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=3 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=5 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<3 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=3 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=3) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+3 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=3 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=3) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 3 UNION ALL SELECT n+1 FROM q WHERE n<6) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=3 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=3) ORDER BY id DESC LIMIT 4
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 3)
SELECT CAST(grp AS TEXT) AS bucket, id>3 AS later FROM cq ORDER BY id DESC
SELECT id+4 AS shifted, label FROM cq WHERE grp<=0 ORDER BY id DESC
SELECT COALESCE(label,'alternative 4') AS note, id FROM cq ORDER BY id LIMIT 5
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=4 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=4 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>4 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+4 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=4 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=4 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=6 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<4 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=4 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=4) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+4 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=4 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=4) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 4 UNION ALL SELECT n+1 FROM q WHERE n<7) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=4 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=0) ORDER BY id DESC LIMIT 5
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 4)
SELECT CAST(grp AS TEXT) AS bucket, id>4 AS later FROM cq ORDER BY id DESC
SELECT id+5 AS shifted, label FROM cq WHERE grp<=1 ORDER BY id DESC
SELECT COALESCE(label,'alternative 5') AS note, id FROM cq ORDER BY id LIMIT 6
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=5 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=5 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>5 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+5 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=5 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=5 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=7 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<5 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=5 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=5) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+5 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=5 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=5) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 5 UNION ALL SELECT n+1 FROM q WHERE n<8) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=5 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=1) ORDER BY id DESC LIMIT 6
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 5)
SELECT CAST(grp AS TEXT) AS bucket, id>5 AS later FROM cq ORDER BY id DESC
SELECT id+6 AS shifted, label FROM cq WHERE grp<=2 ORDER BY id DESC
SELECT COALESCE(label,'alternative 6') AS note, id FROM cq ORDER BY id LIMIT 7
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=6 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=6 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>6 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+6 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=6 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=6 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=8 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<6 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=6 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=6) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+6 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=6 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=6) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 6 UNION ALL SELECT n+1 FROM q WHERE n<9) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=6 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=2) ORDER BY id DESC LIMIT 7
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 6)
SELECT CAST(grp AS TEXT) AS bucket, id>6 AS later FROM cq ORDER BY id DESC
SELECT id+7 AS shifted, label FROM cq WHERE grp<=3 ORDER BY id DESC
SELECT COALESCE(label,'alternative 7') AS note, id FROM cq ORDER BY id LIMIT 8
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=7 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=7 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>7 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+7 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=7 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=7 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=9 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<7 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=7 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=7) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+7 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=7 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=7) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 7 UNION ALL SELECT n+1 FROM q WHERE n<10) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=7 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=3) ORDER BY id DESC LIMIT 8
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 7)
SELECT CAST(grp AS TEXT) AS bucket, id>7 AS later FROM cq ORDER BY id DESC
SELECT id+8 AS shifted, label FROM cq WHERE grp<=0 ORDER BY id DESC
SELECT COALESCE(label,'alternative 8') AS note, id FROM cq ORDER BY id LIMIT 9
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=8 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=8 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>8 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+8 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=8 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=8 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=10 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<8 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=8 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=8) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+8 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=8 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=8) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 8 UNION ALL SELECT n+1 FROM q WHERE n<11) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=8 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=0) ORDER BY id DESC LIMIT 9
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 8)
SELECT CAST(grp AS TEXT) AS bucket, id>8 AS later FROM cq ORDER BY id DESC
SELECT id+9 AS shifted, label FROM cq WHERE grp<=1 ORDER BY id DESC
SELECT COALESCE(label,'alternative 9') AS note, id FROM cq ORDER BY id LIMIT 10
SELECT seq AS k, note AS v FROM cq_view WHERE seq>=9 ORDER BY seq
SELECT grp, COUNT(*) AS n FROM cq WHERE id>=9 GROUP BY grp ORDER BY grp
SELECT CASE WHEN id>9 THEN 'after' ELSE label END AS category FROM cq ORDER BY id
SELECT CAST(id+9 AS NUMERIC(12,3)) AS amount, label FROM cq WHERE grp=1 ORDER BY id
SELECT DISTINCT grp AS bucket FROM cq WHERE id<=9 ORDER BY bucket DESC
SELECT id AS lhs FROM cq WHERE id>=9 EXCEPT SELECT id FROM cq WHERE grp=0 ORDER BY lhs
SELECT id AS x FROM cq WHERE id<=11 INTERSECT SELECT id FROM cq WHERE grp=2 ORDER BY x
SELECT id AS n FROM cq WHERE id<9 UNION SELECT grp FROM cq ORDER BY n DESC
SELECT id, (SELECT COUNT(*) FROM cq b WHERE b.id<=a.id) AS tally FROM cq a WHERE id>=9 ORDER BY id
SELECT q.id, q.label FROM (SELECT * FROM cq WHERE id<=9) q ORDER BY q.id
SELECT a.id AS aid, b.label AS joined FROM cq a LEFT JOIN cq b ON b.id=a.id+9 ORDER BY a.id
SELECT a.id,b.label FROM cq a INNER JOIN cq b ON a.grp=b.grp WHERE a.id=9 ORDER BY b.id
WITH q AS (SELECT grp,id,label FROM cq WHERE id<=9) SELECT label FROM q ORDER BY id DESC
WITH RECURSIVE q(n) AS (SELECT 9 UNION ALL SELECT n+1 FROM q WHERE n<12) SELECT n FROM q ORDER BY n
SELECT id AS n, ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) AS seq FROM cq WHERE id>=9 ORDER BY n
SELECT id FROM cq WHERE id IN (SELECT id FROM cq WHERE grp=1) ORDER BY id DESC LIMIT 10
SELECT note FROM cq_view ORDER BY seq LIMIT (SELECT 9)
SELECT CAST(grp AS TEXT) AS bucket, id>9 AS later FROM cq ORDER BY id DESC
SELECT 'cq_seq'::regclass AS sequence_id
SELECT CAST('cq_seq' AS REGCLASS) AS sequence_id
SELECT
SELECT DISTINCT
SELECT TOP 0
WITH unused AS (SELECT 1) SELECT
