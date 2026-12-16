# WGS84 inverse reference fixture

[GeodTest-short.dat.gz](https://sourceforge.net/projects/geographiclib/files/testdata/GeodTest-short.dat.gz/download)
is the published one-in-fifty subset of the
[WGS84 geodesic test set](https://doi.org/10.5281/zenodo.32156).
The [dataset record](https://api.datacite.org/dois/10.5281/zenodo.32156)
specifies [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/).
The SHA-256 of the compressed download is
`31d376e8158f7af26277d887d7a1e7726e14d172db5a848a1730dd4886ab6121`.

`GEODESICS.tsv` preserves columns 1, 2, 4, 5 and 7 of all 10,000 rows in
file order, with a header and tabs. Positions are in degrees, latitude first.
The first 2,000 lines are general cases. The remaining groups of 1,000 cover
near antipodes, short paths, one end near a pole, both ends near opposite
poles, near meridians, near the equator, vertex pairs and near-vertex ends.

To reproduce the fixture from the verified download, run

```sh
gzip -dc GeodTest-short.dat.gz | awk 'BEGIN {OFS="\t";print "lat1","lon1","lat2","lon2","metres"} {print $1,$2,$4,$5,$7}' > GEODESICS.tsv
```
