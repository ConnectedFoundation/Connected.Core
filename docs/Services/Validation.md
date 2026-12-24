# Request validation

Every service call validates its request (`IDto`) before the operation runs
(`src/Connected/Services/Validation/ValidationContext.cs`, called from `Service.Validate`).

## Before the walk: a value that cannot be read

A request is read into the object its operation takes (`RequestMerger`) before anything is validated. A value that is not what
its field holds ends the request with a `ValidationException` (400) that names the field and the value:
`The value of the 'parts[1].mass' field cannot be read: 'heavy'.`

- **Refused:** a text that is no date, number, flag or name of the enum; an empty text for anything but a text; a number too large for
  its field; a list or an object where one value belongs, and the other way round; an object where a list belongs; a body that is not
  an object. The first one found is told.
- **Not refused:** a field left out or sent as null (whether it may be missing is for the walk below), a name the operation does
  not know, and one value where a list belongs, which is read as a list of one.
- **Patches:** `EntityTopic.Patch` and `TryGetProperty` read the changed values the same way.
- **Own binders:** a DTO with a `[DtoBinder]` is read by its binder. One that calls `Serializer.Merge` still drops what does not fit.
- **Not covered:** gRPC requests and copies between objects of the server use `Serializer.Merge`, which passes over what does not fit.

Tests: `tests/Connected.Net.Tests/Rest/UnreadableValueTests.cs`.

## What is walked

- The request object and, recursively, every complex public member and every item of every collection member.
- On each object: the `System.ComponentModel.DataAnnotations` attributes of its public members (`Required`, `Range`, ...),
  enum values that must be defined, and `<script>` in writable string members. Then its non-public members' attributes.
- Not walked: null, `Type`, primitives and every value type, and members marked `[SkipValidation]` (they are not even
  read).
- The failures are thrown together as one `ValidationException`; validator middleware (`IValidator<TDto>`) runs only when
  the walk found none.

## What the refusal says

- Every fault found is named in one message, in the order the members are declared, separated by a space:
  `The material field is required. The supplier field is required.` A caller can correct them all before it tries again.
- A single fault keeps its own message, unchanged. The same message is told once, also when many items of a collection share it.
- The walk goes one level at a time: faults inside a complex member or a collection item are looked for only when the object
  above has none, because an object that is itself wrong would give repeated or misleading messages about what it holds.

## How the walk ends

- **Each object once.** Objects already walked are kept by reference in a set (`ReferenceEqualityComparer`), so a cycle
  ends and an object reached twice is walked once. Telling whether an object was seen is one lookup; nothing is hashed by
  value, so a record that holds itself is safe.
- **New equal copies.** A member that hands back a new object equal to one above it on the way down (a record's
  `this with { }`, or two records handing back each other) is not walked: it would otherwise produce new references
  forever. Only the path above the current object is compared by `Equals`, so the cost is linear in the number of objects.
- **Equal objects in different places** are each validated (an invalid one among equal-looking ones fails the request).
- **Known limit:** two distinct records of the same type that refer to each other in a loop overflow the stack inside the
  compiler-generated record `Equals`, as they did before this walk was changed.

## Large requests

A request carrying large in-memory data the server built itself (a projected view, a snapshot) should mark that member
`[SkipValidation]`. Walking it finds nothing and costs time in proportion to its size.

History: the visited check was a list searched item by item, O(n²) over the objects of the request; a request carrying
about 100k objects did not finish validating in an hour.
Tests: `tests/Connected.Net.Tests/Validation/ValidationContextTests.cs`.
