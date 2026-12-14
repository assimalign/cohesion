SELECT * FROM t ORDER BY id
SELECT t.*, g AS again, g*2 AS twice FROM t ORDER BY g, id
SELECT id FROM t WHERE g=23 ORDER BY id
SELECT g FROM t WHERE a=2 AND id>0 ORDER BY g,id
SELECT g AS value_read, COUNT(*), SUM(g), MIN(g), MAX(g) FROM t GROUP BY g HAVING MAX(g)>0 ORDER BY g
SELECT id, SUM(g) OVER (PARTITION BY b ORDER BY id), ROW_NUMBER() OVER (ORDER BY g,id) FROM t ORDER BY id
SELECT id, (SELECT MAX(r.g) FROM t r WHERE r.g<=l.g) AS previous FROM t l ORDER BY id
SELECT id FROM t WHERE g IN (SELECT g FROM t WHERE b=3) ORDER BY id
SELECT l.id,r.g,r.b FROM probe l JOIN t r ON l.k=r.g ORDER BY l.id,r.id
SELECT l.id,r.g FROM t l JOIN t r ON r.g=l.g WHERE r.g>0 ORDER BY l.id,r.id
SELECT p.id,r.* FROM probe p LEFT JOIN t r ON r.g=p.k ORDER BY p.id,r.id
SELECT p.id,r.g FROM probe p JOIN t r ON p.id=r.id ORDER BY p.id
SELECT * FROM t x JOIN (SELECT k AS g FROM probe) y USING(g) ORDER BY id
SELECT x.id, s.g FROM t x CROSS JOIN LATERAL (SELECT x.g AS g) s ORDER BY x.id
SELECT * FROM frozen ORDER BY id
SELECT id, lookup_value(id) AS got FROM t ORDER BY id
SELECT * FROM read_set(1)
WITH c AS (SELECT id,g FROM t) SELECT g, id FROM c ORDER BY g, id
SELECT DISTINCT g FROM t ORDER BY g
SELECT DISTINCT ON (g) g,id FROM t ORDER BY g,id
SELECT id,g FROM t WHERE id=1 FOR UPDATE
SELECT g FROM t WHERE id=1 FOR SHARE
SELECT g FROM t ORDER BY id LIMIT 2 OFFSET 1
SELECT column_name,is_generated,generation_expression,column_default FROM information_schema.columns WHERE table_name='t' ORDER BY ordinal_position
SELECT g, (SELECT t.g) AS same_g FROM t GROUP BY g ORDER BY g
SELECT g, COUNT(*) FILTER (WHERE g>10) FROM t GROUP BY g ORDER BY g
SELECT p.id,r.g,l.g FROM probe p LEFT JOIN t r ON p.id=r.id LEFT JOIN t l ON r.g=l.g ORDER BY p.id,l.id
SELECT l.id,r.id,l.g,r.g FROM t l FULL JOIN t r ON l.g=r.g ORDER BY l.id,r.id
SELECT l.id,r.id,l.g,r.k FROM t l FULL JOIN probe r ON r.k=l.g ORDER BY l.id,r.id
SELECT l.g,r.g FROM t l FULL JOIN t r ON r.id=l.id ORDER BY l.id,r.id
SELECT * FROM (SELECT g,id FROM t) d ORDER BY g,id
SELECT t.*, r.* FROM t CROSS JOIN LATERAL (SELECT t.*) r ORDER BY t.id
SELECT ABS(g),g+100 FROM t WHERE g BETWEEN 0 AND 5000 ORDER BY g,id
SELECT g,COUNT(*) OVER (PARTITION BY g) AS cnt FROM t ORDER BY g,id
SELECT SUM(g) AS total, MIN(g) AS lo, MAX(g) AS hi FROM t WHERE g>=0
SELECT g FROM t WHERE a=2 ORDER BY g,id
SELECT id FROM t WHERE EXISTS (SELECT 1 FROM probe p WHERE p.k=t.g) ORDER BY id
SELECT g FROM t UNION SELECT k FROM probe ORDER BY g
