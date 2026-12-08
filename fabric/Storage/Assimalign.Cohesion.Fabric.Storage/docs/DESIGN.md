# Storage resource model design

`VolumeResource` derives from Fabric's `Resource<VolumeResourceProperties>`, the same shape as the web resource. Its
category is `cohesion.storage/volume`. `VolumeResourceProperties` holds the capacity in bytes, the access mode and the
reclaim policy, all settable. A declaration or binding can reference the volume by
`ResourceId.GetStorageVolumeId(name)`.

**The category and the ID helper are static extension members.** `StorageResourceExtensions` adds
`ResourceCategory.StorageVolume` and `ResourceId.GetStorageVolumeId(name)`, and the `Storage` section of a model
builder. The class declares the `Assimalign.Cohesion.Fabric` namespace, so a caller that already imports the model
needs no second import to name them.

**The section sets what the caller supplies and nothing else.** `builder.Storage.AddVolume(name, size, configure)`
creates the volume, sets its capacity from the `VolumeSize` and then runs the callback. The second overload takes a
function that creates the volume from the model context. `VolumeSize` holds a positive byte count and converts from a
string such as `10Gi`: a whole number that ends in `Ki`, `Mi`, `Gi` or `Ti`. A string it cannot read throws
`ArgumentException`. No rule on the volume's properties runs in the section.

**Checks run at admission, not at construction.** `VolumeResource.CreateDefinition` returns a
`VolumeResourceDefinition`, whose `ValidateAsync` reports each broken rule as an error diagnostic with a code and the
path of the property:

| Code | Path | Rule |
| --- | --- | --- |
| `StorageVolumeCapacityInvalid` | `capacityBytes` | The capacity must be above zero |
| `StorageVolumeAccessModeInvalid` | `accessMode` | The access mode must be a declared value |
| `StorageVolumeReclaimInvalid` | `reclaim` | The reclaim policy must be a declared value |

**What a change may replace.** A change through the resource manager's API may replace `capacityBytes` and nothing
else. The definition lists it in `Writable`, and the changed definition passes the same rules.

**The document.** The volume writes and reads itself through `ResourceModelWriter` and `ResourceModelReader`, as every
readable resource does:

```json
{ "capacityBytes": 10737418240, "accessMode": "ReadWriteOnce", "reclaim": "Delete" }
```

`capacityBytes` is required on read. `accessMode` and `reclaim` take `ReadWriteOnce` and `Delete` when absent.
Enumerations travel by name. An unknown property, a missing capacity or a name that is not a declared value makes the
serializer refuse the document with an `InvalidDataException` that names the field. The project has no JSON type of
its own.
