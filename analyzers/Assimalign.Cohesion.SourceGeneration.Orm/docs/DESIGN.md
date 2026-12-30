# Assimalign.Cohesion.SourceGeneration.Orm Design

## Design intent

A model builder has to know what an entity class holds, and a query has to create objects of it. In an application that
is trimmed or compiled ahead of time nobody can ask the class when the application runs, so the generator asks it while
it compiles and writes the answer down as code: what the class holds, and how an entity is created from its stored
values, read and changed. Where a mark names a model, it writes the class first and then describes it like any
other. It does no more than that. Stored names, keys and which relationship leads where belong to a model builder, so
one class can be part of several models and of several databases.

The steps run from top to bottom, and an arrow means "then".

```mermaid
flowchart TD
    Mark["Classes and the assembly are marked [OrmEntity]"] --> Find["ForAttributeWithMetadataName finds the marks"]
    Find --> Models["ModelReader decides what the entity of each listed model holds"]
    Models --> Declare["The declarations of these entities join the compilation as text"]
    Declare --> Read["EntityReader reads every entity"]
    Read --> Refused["Refusals and warnings: COHORM0001 to COHORM0011"]
    Models --> Refused
    Read --> Write["EntityWriter writes one file for each entity"]
    Refused --> Report["EntityGenerator reports them"]
    Write --> Report2["EntityGenerator adds the files"]
```

| Class | Knows |
| --- | --- |
| `EntityGenerator` | Finds the marks, reports, and adds the files |
| `EntityReader` | Every rule about what an entity stores, and which constructor gives it back |
| `Shape`, `Part` | How one value is taken apart into its stored values and put together again |
| `ValueCasts` | Which type a value object casts to and from |
| `ModelReader` | Which models are listed, and which class each of them gets |
| `ModelAnalysis` | What an entity takes over from its model, and whether both casts can be written |
| `ModelGraph` | What only the whole list tells: circles, the properties that lead back, and which classes can be public |
| `EntityWriter`, `ConversionWriter` | The text of a class, and of its casts |
| `AccessWriter` | The text of the members that create, read and change an entity |

## Decisions

### The class implements an interface, and nothing is registered

The generated part of the class implements `IOrmEntity<TSelf>`, whose members are static. A model builder names
the class as a type argument and calls them, so there is no table to fill at startup and nothing to look up.
The compiler checks the rest: a class without a description does not fit the constraint. The members are
implemented explicitly, so that an entity does not show them to the code that uses it.

The members that create, read and change an entity are in the same interface. A second type for each entity would have to
be found again when the application runs.

### A value travels as an object, in the type that is stored

`Create` and `GetValues` work on a list of `object?`, in the order of the rows with a stored type. A `UserId` is in there
as its `Guid`, and an enum as the enum.

- **Why not typed readers.** One method per value would save the box of a number. A database client hands its rows over as
  objects already, and every database here would need readers of its own.
- **The type is exact.** A `short` where the class has an `int` is an `InvalidCastException`. The database package
  converts, because only it knows what its database returns.
- **A collection of values is an array of the stored type of its elements**: a `List<UserId>` is a `Guid[]`. An element
  that can be `null` is a `Guid?`. That is the form in which a database takes and returns a list, and the others are left
  as they are.
- **`Create` checks nothing.** A required value that is missing is the mistake of the caller, which knows the column.

### A setter that the class cannot call is reached through the runtime

A private setter in a base class, an `init` setter once the object is there and the private constructor of a value object
are out of reach for C# code in the entity. `[UnsafeAccessor]` declares a method that the runtime binds to such a member,
and NativeAOT does that while it compiles, so nothing is looked up when the application runs. The generated class keeps
these methods in a nested class, `OrmEntityAccess`. Everything that C# allows is written as C#.

### A generated class is read like one that was written by hand

A source generator does not see what it writes. `[OrmEntity(typeof(User))]` therefore becomes the text of a class with
its attribute, its base class and its properties, and that text is added to the compilation. From then on it is a
class like any other: `EntityReader` reads it by the same rules, and it can lead to a class that was written by hand
and the other way round. Describing a model directly would need every rule twice.

The price is that the whole list of marks is needed to write one entity. An edit anywhere in the project reads all of
them again, and only the files whose text changed are written.

### The class of a model has one name

It is `<Model>Entity`. A `partial` class of exactly that name is completed, in whatever namespace it is: an editor gives
a file in a folder the namespace of that folder, and a class that was passed over would lose its properties without a
message. Two of them are an error that asks for a mark on one. When there is none, the entity is written into the root
namespace. A class that is not `partial` is only in the way there, and anywhere else it is somebody else's.

Any other name has to be said, with the model in the mark of the class. The generator does not look for a class that
might be meant: one that it missed would give two entities for one model.

### A cast keeps everything, or the build says what it loses

A client that sends an object and gets it back expects the same values. `COHORM0009` names every property that a
generated cast cannot set, in both directions.

- **A relationship that cannot be set is an error** when it is an automatic property of the model, because an entity
  without it would look as if the model had none. One that computes its value gets the warning, because it often shows a
  private list, as `IReadOnlyList<Line> Lines => _lines` does. Every other computed value is left out without a word.
- **What the generator cannot write, the application can.** Most reasons in `COHORM0008` that concern a cast say so. A
  cast in a `partial` class takes the place of the generated one.
- **The values are shared and not copied.** `Info` of the entity is the same object as `Info` of the model, and so is a
  list of values. A list of entities is a new one, because its elements are.
- **Objects that lead back to themselves stay the same objects.** A category with a parent and children would otherwise
  never end. The casts of every class that leads to such a circle pass a dictionary along and look there first. Each
  direction has circles of its own, because a property that one cast cannot set ends the way in that direction only.
- **A class that leads to no circle remembers nothing.** A product that two order lines hold becomes two entities with
  one key. The dictionary would cost every simple cast something and help few. `[.. rows]` converts each element on its
  own for the same reason.
- **A cast that was written by hand ends the way.** The generated ones call it without the dictionary, so inside a
  circle it has to leave out what leads back.
- **An object keeps its kind.** The casts of a base class look for the derived classes first, so a list of notifications
  still holds its e-mails afterwards. A derived class that nobody listed is converted as its base, as long as no other
  model of that hierarchy is listed. Once one is, the cast to the entity throws and names the class, because the
  project keeps the kinds apart and this one would come back as another. The casts of an abstract base throw in any
  case, because there is nothing to create.

### A converted entity knows what its model did not have

`CheckedAt` of an `OrderEntity` is not in the model `Order`. After the cast it has its initial value, and an update must
not store that over the real one. The generated cast to the entity therefore remembers the initial values of such
properties, and `HasValue` compares: once a value is another one, somebody set it.

- **Why not a list of what was set.** The properties belong to the application, and most of them are written by hand, so
  no setter could note anything.
- **A value object counts as a whole.** Who sets an address of a street without a city means the whole address, so its
  city counts as set too.
- **What is lost.** Setting a value to exactly what it was initially looks like not setting it.
- **A cast that was written by hand remembers nothing**, because only its author knows what it sets. Every value of such
  an entity counts.

### One mistake is one error

A property that is refused is left out, and the class is still generated. Without that, every call that takes the
entity would report `CS0311` as well, and the real error would be one of many. For the same reason a model that gives
no entity still gets a class with its values, and the casts do nothing but throw. A class that cannot be generated at
all is the exception, because there is nothing to write: `COHORM0001`, `COHORM0002`, and `COHORM0008` for a mark that is
refused.

- **A property is reported once**, for the class that declares it. An entity says nothing about what it inherits from
  another entity of the project. `COHORM0005` is the exception, because the constructor of each class decides
  whether a value can be given back.
- **A mistake in a base model is one mistake.** The models that derive from it do not repeat it.
- **While a mark is refused, only the marks are reported.** Every class that leads to the missing entity would be one
  more error, and all of them would be gone with the first.

### The generated file gives no warnings

It starts with `#nullable enable` and `#pragma warning disable`. The file repeats the types of the application, and
each of them can carry a warning that the application turned off where it wrote the type: it is obsolete or
experimental, or its name is in lower case. Nobody can turn a warning off in a file that is written again in every
build.

A property marked `[Obsolete("…", true)]` is an error wherever it is used, and no pragma turns an error off. It is stored
all the same, so the generated members that use it are marked `[Obsolete]` themselves, where C# allows it.

### Symbols do not leave the reader

The result of a read holds text and positions, and it compares by value. Roslyn compares it with the result
of the previous read and writes the file again only when they differ. A symbol never compares equal to the
one of the next compilation, and it keeps the old compilation in memory.

A diagnostic keeps its `Location`, the one object of the compiler in a result. The compiler finds a
`#pragma warning disable` only through the file that the location belongs to.

The declarations that the generator adds to the compilation are in a file of their own, `OrmEntities.g.cs`, which the
project never sees. Nothing can be reported there, so what is wrong with a generated property is reported at the mark of
its model.

## How a class is read

Which values an entity stores is described in the [design of
`Assimalign.Cohesion.Orm`](../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#which-values-are-stored).
What a change of the reader has to keep:

- **Order.** Properties come in the order of the class, with a base class first. A property that is declared
  again with `override` keeps its first place and takes the last declaration. One that leaves an accessor out inherits
  it, so there the declaration of the base class stays.
- **Relationships.** A property is a relationship when its type is a class marked `[OrmEntity]`, or a list of one:
  `List<T>`, or one of the interfaces that a `List<T>` implements. Only its name is written, because what it leads
  to is declared in the model. A property that was inherited from a class without the mark counts as well.
- **Setters.** A relationship needs one that this project can see, because a query creates the object first and
  fills its relationships later. A constructor parameter is enough for a value and not for a relationship. A
  computed property is left out without a word, as a computed value is.
- **Constructors.** A parameter gives a value back when it has the name of the property and its type, or a type that
  the property's type implements, as `IEnumerable<string>` for an `IReadOnlyList<string>`. One that is passed with
  `in` counts too. In this project any constructor counts, also a private one, as it does for Entity Framework. One of
  another project has to be visible here.
- **One constructor gives everything back.** A query calls one, so it has to take every automatic property without a
  setter, and nothing that is not a property. Among those it is the one that takes the most properties without a
  setter, then one that this project can call, then the one with the fewest parameters: everything else is set
  afterwards. A `Money` with an amount, a currency and a computed text can also have a constructor that reads the text.
  The text is then not stored. When two constructors take different computed properties and nothing decides between
  them, that is an error, because the order of the constructors in the file says nothing.
- **Required.** A value is required when its type is a non-nullable value type, or a reference type that is annotated
  as not null. Code without nullable annotations says nothing, so it is not required. Each row speaks for its own
  member, and the model puts the steps of a path together.
- **Value objects.** Their members are read by the same rules and with the path of the property in front. One
  that stores several members has a row of its own, without a stored type, and the rows of its members follow.
  One that stores a single member is that member: its path is the path of the property, its type is the value
  object, its stored type is the stored type of the member, and it is required only when both are.
- **Value objects with casts.** One that anybody can create from its public properties is described by them, also when
  it has casts. A property holds a value when it has a setter, when it is automatic, or when a public constructor has
  a parameter for it. The last one counts because another project does not show whether a getter computes something,
  and the rows must not depend on where the type is declared. One public constructor has to exist that needs nothing
  but such properties, and what it does not take needs a public setter. A struct can always be created without
  arguments, so one that has more fields than such properties needs a constructor that takes one of them. Everything
  else is one row, when it casts to and from one type to store.
- **The type to store** is a type of .NET, an enum or an array. A type in a `System` namespace that is not one of .NET
  counts when nothing is cast to it, such as the `Ulid` of `Assimalign.Cohesion.Core`. The cast to the stored type may
  come from a base class, and the cast from it may not, because it would give back the base class. When there are
  casts to and from several types, the one that an automatic property has decides. A cast that can give `null` for a
  value that is there makes the value not required.
- **Types in a `System` namespace, and collections.** Each is a single value, and its properties are never read. When it
  is not one of .NET and casts to and from exactly one type, it is stored as that type, and otherwise as itself. Whether
  it can be created again is not asked, because the database gives it back whole.
- **Types.** A type is written with its full name and without nullable annotations. `Nullable<T>` is written
  as `T`, a tuple as C# writes it, such as `(int Number, string Name)`, and the type `dynamic` as `object`.

## How a class is written from a model

- **What the application declares wins.** A property, a cast or an accessibility in a `partial` class is not written
  again. A property that this class inherits counts as well. A method or a field with the name of a model's property
  is an error, because the value would have no place.
- **Accessibility.** The class is `public`. It is `internal` when its model or a type around the class is not public,
  and when the class shows a type that is not: as its base class, or in the signature of a public or protected member. A
  type that this project cannot see does not count. The class is `abstract` when the model or the part of the
  application is, and `sealed` unless the application has a part of it or another entity derives from it.
- **Values.** The type of a property is written as the model has it. Where the model says nothing about `null`, the
  line is written under `#nullable disable`, or the value would become required.
- **Lists.** Every list becomes a `List<T>?`, also an array or a set. The cast to the model builds the kind that the
  model has. A list is an array with one dimension, `List<T>` and the interfaces it implements, or any other
  collection of .NET that has one type argument and that `[…]` can create. A stack is not one, because `[…]` would
  turn it around.
- **The property that leads back** is written when exactly one list of a model leads to another model, and that one
  has no property that leads back. A list of a derived class counts for its base as well. With two lists nothing says
  which of them an object belongs to. A property of the application that leads to the same entity takes its place.
  Nothing is written where the name is taken, by a property, by the class itself or in a class that derives from it, or
  where the entity it would lead to cannot be seen. A class gets no property for a list of itself, so a tree declares
  its `Parent`.
- **The cast to the model** calls the constructor that gives back the most properties without a setter, then the one
  with the fewest parameters. Each parameter needs a property or a default. A constructor that is obsolete with an
  error is left alone. A relationship is handed over with the type of its parameter, so that C# calls the constructor
  that was chosen and not another one that takes it as well. Everything else is set in the initializer, except a
  relationship inside a circle: that one waits until the object is in the dictionary. A list that is `null` is empty in
  a model that does not allow `null`.
- **The cast to the entity** uses the constructor without parameters. What the model does not have keeps its default.
  A list that is `null` stays `null`, whatever the model says, because a client can send it.
- **`null` stays `null`.** When the application declared a property with another type than the model has, a cast stands
  between the two. It is not called for `null`, because few casts expect it. The same goes for a cast between a model
  and its entity that the application wrote.
- **Derived models.** The entity of a derived model derives from the entity of its base, and has one more cast for every
  listed model above its own. Without it `User user = adminEntity` would be ambiguous (`CS0457`).

## What is refused

| Diagnostic | Reported on | Then |
| --- | --- | --- |
| `COHORM0001`, not `partial` | The name of each type that is not | Nothing is generated |
| `COHORM0002`, generic, static, file-local or nested in a generic type | The name of the class | Nothing is generated |
| `COHORM0003`, an entity, its model or a base class of its model is stored as a value, or a type that leads to one or contains itself | The property, or the entity class when the property is in another assembly | The property is left out |
| `COHORM0004`, a value object that cannot be stored and restored | The same | The property is left out |
| `COHORM0006`, a relationship without a setter | The same | The property is left out |
| `COHORM0008`, a mark that is refused: no usable class, a model that is listed twice, or a name that is taken | The mark | Nothing is generated for it |
| `COHORM0008`, a model that gives no entity | The mark that names the model | The class is generated with its values, and its casts throw |
| `COHORM0010`, a property that hides another | The property that hides | The property is stored once, as the derived class declares it |
| `COHORM0011`, no constructor gives the values back | The name of the class, or the mark that names its model | The class is described, and `Create` throws |

- **Generic and file-local classes.** A model is about one table or one node, so it needs one class with one
  name. A generated file cannot name a class that is local to another file.
- **An entity as a value.** An entity that is read as a value would be copied into the other one. The generator looks
  for one in the type of the property, in what an array, a collection or a framework type contains, and in the
  properties of a value object, however deep it is. The message names the class that leads to the entity, because that
  is the one somebody forgot to list or to mark. The generator does not look into the type arguments of a value
  object: an `Id<Post>` that wraps a `Guid` is a typed id and not a post, also in a list. It does not look into a
  value that is stored through casts either, because nothing else of it is stored.
- **The model of an entity as a value.** A listed model, or a class that an entity derives from, is what a client sees
  of an entity. Stored as a value it would be a copy that no longer follows the entity. A base class of a listed model
  is refused as well: the object can be a `User` where the property says `Party`, and what a `User` adds would be
  lost. The message asks to list the base class too.
- **An abstract class or an interface as a value** cannot be created again. An abstract class can have casts and is
  stored through them. An interface cannot have any, so the property needs the class or struct in its place.
- **What the message asks for.** An array, a set, a dictionary or a collection class of an entity becomes a `List<T>`. A
  class that leads to an entity has to become one, because only an entity can have a relationship: it is listed when a
  model holds it and marked when the application wrote the entity. Otherwise the entity has to be taken out of it.
- **A type that contains itself** has no last member, so it cannot be spread over a fixed list of values. A
  generic type can do that without repeating, as a `Node<T>` with a `Node<List<T>>` does. The reader therefore
  also refuses a type whose type arguments are more than eight levels deep. The message names the first class on the
  way from the property that contains itself, because that is the one to list.
- **A property that hides another.** The object has two values, and a client that has it as the base class sees the
  one that is not stored. `override` has one value, so it stays allowed.
- **A property with the name of its entity**, such as `UserEntity` in the model `User`. C# allows no member with the
  name of its class, so the message asks for another name for the entity.

## What the generator cannot see

A private setter or constructor in another project, an internal one unless that project names this one in
`InternalsVisibleTo`, and everything that another generator writes in the same project. The Orm
[design](../../../libraries/Orm/Assimalign.Cohesion.Orm/docs/DESIGN.md#which-values-are-stored) says what follows
from that.

A hidden setter looks the same as no setter at all, so the property would be left out without a word.
`COHORM0005` warns about it. The reader knows such a property by its getter: the compiler marks the getter
of an automatic property as its own code, and a reference assembly keeps the mark. A computed property is not
marked, so it gives no warning. The warning is not given inside a project, where the declaration says
that there is no setter. For a relationship the same case is an error, `COHORM0006`, in a project and across
projects: a value without a setter is often meant that way, and a relationship that nobody can load is not.

A type that another generator writes, or whose assembly is not referenced, is unknown when this generator runs, and
nothing can be said about its values. `COHORM0007` warns about such a property of a marked class. A listed model with
one gives no entity (`COHORM0008`), because its casts could not keep the value, unless the application wrote the
property and both casts. The compiler often says nothing: after all generators ran the type is there, and a property
of another assembly is not compiled here. A member with a known type that another generator writes cannot be warned
about, because nothing of it is there. MSBuild writes sources for the SDK's `ValueType` and
the repository's `CohesionValueType` before compilation. The generator sees both like any other type.

A model that another project lists is not known here either. The entities of a model and of the models it leads to
belong in one project. To refer to an entity of another project, the application declares the property in a `partial`
class, with that entity as its type.

Some of these properties are meant to be left out. `#pragma warning disable` with the id of the warning, on the line
before the class, says so for that class. `COHORM0007` is reported at the property. When the class inherits it from a
class of the same project, the line goes before that property.

## Delivery and tests

The generator inherits `netstandard2.0` from `analyzers/Directory.Build.props` and references Roslyn only. It
has no package of its own. `Assimalign.Cohesion.Orm` names it with `CohesionAnalyzerReference`, so the
package of that library carries it, beside the contract that its output compiles against. The .NET SDK loads
the analyzers of every package in the restore graph, so an application that references only
`Assimalign.Cohesion.Database.Sql.Orm` runs it too. A project reference passes no analyzer on, so each test project and
sample here that declares entities names the generator itself.

- `Assimalign.Cohesion.SourceGeneration.Orm.Tests` compiles source against the real `Assimalign.Cohesion.Orm`,
  loads the result, reads the descriptions and runs the casts. Two tests pin the text of a whole file.
- The tests of `Assimalign.Cohesion.Orm` and of each database map entity classes that the generator described.
- [`Assimalign.Cohesion.Orm.AotSample`](../../../libraries/Orm/Assimalign.Cohesion.Orm/samples/Assimalign.Cohesion.Orm.AotSample/Program.cs)
  does the same in an application that was compiled ahead of time.

## Not covered

- **A mistake in a model**, such as a relationship that nobody declared. Only `Build` knows the whole model.
- **What a collection holds**, apart from entities. A collection is one stored value, whether the database can
  store it or not.
- **What a cast leaves out.** A value object that is stored through its casts keeps what the casts keep. Nothing warns
  about its other public properties, because most of them are computed.
- **A model that leads to one that nobody listed**, when that one leads to no entity. It is stored as a value, because
  an address looks the same and is meant that way.
- **A long chain of objects.** A cast calls the cast of the next object, so a few thousand objects in a row, each one
  holding the next, fill the stack.
- **A list that has only a getter.** Entity Framework fills it, and here it is an error that asks for a setter or for a
  cast of the application.
- **A public field.** Only properties are read, and nothing warns about a field.
- **The initial values of a model and its `required`.** An initial value of another project cannot be seen, so no
  generated class has one. The cast from the model takes what the object has.
