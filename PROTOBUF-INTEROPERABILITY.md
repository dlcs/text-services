# Protobuf artefacts: format and interoperability

The search-index artefacts that TextServices stores, `text.bin` and `autocomplete.bin`, are standard
[Protocol Buffers](https://protobuf.dev/) messages. Any language with a protobuf library can read them using
[`textservices.proto`](src/TextServices.Core/Models/textservices.proto), with no .NET involved. They are written by
[protobuf-net](https://github.com/protobuf-net/protobuf-net), but they don't depend on any protobuf-net-specific
encoding. This document explains the format and how to read it. It also sets out the rules that keep it that way,
which apply to any future change to `TextServices.Core/Models`.

## What is stored

`ITextStore` (filesystem or S3) holds one bare message per file in each job's folder or prefix. There is no length
prefix, compression or envelope.

| File | Message | Holds |
| --- | --- | --- |
| `text.bin` | `Text` | The full text (normalised and raw), every word with its box, one entry per page, and figure regions |
| `autocomplete.bin` | `AutoComplete` | Words grouped by their first 3 characters, for autocomplete |

The other artefacts in the folder (`manifest.json`, `rawtext.txt`, `figures.json`, `annotations.json` and so on)
are JSON or plain text and are not covered here.

## The schema

[`src/TextServices.Core/Models/textservices.proto`](src/TextServices.Core/Models/textservices.proto) is the
published schema. The C# classes in the same folder remain the source of truth, and a test keeps the two in step
(see [How the schema is kept honest](#how-the-schema-is-kept-honest)). Field names follow the C# property names.
Only the numbers and types matter on the wire, but generated code in other languages uses the names.

### `Text` (root of `text.bin`)

| # | Field | Type | Meaning |
| --- | --- | --- | --- |
| 1 | `NormalisedFullText` | string | Every word, normalised and joined by single spaces. Search runs against this |
| 2 | `RawFullText` | string | Every word as extracted from the source, joined by single spaces. Used for snippets |
| 3 | `Words` | map<int32, Word> | Every word, keyed by its start position in `NormalisedFullText` (equal to `Word.PosNorm`) |
| 4 | `Images` | repeated Image | One entry per page (IIIF Canvas), in sequence order |
| 5 | `ComposedBlocks` | repeated ComposedBlock | Non-text regions (tables, illustrations, figures) |

### `Word`

| # | Field | Type | Meaning |
| --- | --- | --- | --- |
| 1 | `ContentRaw` | string | The word as extracted from the source |
| 2 | `ContentNorm` | string | The normalised word |
| 3–6 | `X`, `Y`, `W`, `H` | int32 | Bounding box in Canvas pixel coordinates |
| 7 | `Wd` | int32 | Sequential word number across the whole document |
| 8 | `Li` | int32 | Line number within the source page |
| 9 | `Sp` | int32 | Width of the space after the word, in Canvas pixels (0 at the end of a line) |
| 10 | `Idx` | int32 | Zero-based index into `Text.Images`: the page the word is on |
| 11 | `PosNorm` | int32 | Start position in `NormalisedFullText` |
| 12 | `PosRaw` | int32 | Start position in `RawFullText` |
| 13–14 | `StartMs`, `EndMs` | int32 | Time span in milliseconds, for temporal (VTT) content only |

### `Image` (a page)

| # | Field | Type | Meaning |
| --- | --- | --- | --- |
| 1 | `StartCharacter` | int32 | `PosNorm` of the page's first word |
| 2 | `ImageIdentifier` | string | The page identifier, usually the IIIF Canvas id |
| 3 | `IsTemporalContent` | bool | True for a temporal (VTT) Canvas |
| 4–5 | `Width`, `Height` | int32 | Canvas size in pixels, 0 when unknown (temporal content, or an index built before sizes were recorded) |

### `ComposedBlock`

| # | Field | Type | Meaning |
| --- | --- | --- | --- |
| 1 | `ImageIndex` | int32 | Zero-based index into `Text.Images` |
| 2–3 | `StartCharacter`, `EndCharacter` | int32 | Where the block's words start and end in `NormalisedFullText` |
| 4 | `ComposedBlockIndex` | int32 | Sequential index of the block in the document |
| 5–8 | `X`, `Y`, `W`, `H` | int32 | Bounding box in Canvas pixel coordinates |
| 9 | `BlockType` | string | The ALTO block type, such as `Table`, `Illustration` or `Figure` |

### `AutoComplete` (root of `autocomplete.bin`)

| # | Field | Type | Meaning |
| --- | --- | --- | --- |
| 1 | `Buckets` | repeated entry | One entry per 3-character prefix: `Key` (field 1, string) is the prefix and `Value` (field 2, repeated string) the words that start with it |

In C# this is a `Dictionary<string, HashSet<string>>`. proto3 maps cannot hold a list as a value, so the schema
spells it as a list of key/value entry messages. The bytes are identical to what protobuf-net writes for the
dictionary.

## Reading the files from another language

The pattern is the same everywhere: get types from `textservices.proto`, then parse the whole file as `Text` or
`AutoComplete`.

### Python (tested)

```bash
pip install protobuf grpcio-tools
python -m grpc_tools.protoc -I src/TextServices.Core/Models --python_out=. textservices.proto
```

```python
import sys
from pathlib import Path

import textservices_pb2 as ts

folder = Path(sys.argv[1])

text = ts.Text()
text.ParseFromString((folder / "text.bin").read_bytes())

print(f"{len(text.Images)} pages, {len(text.Words)} words")
for page in text.Images[:3]:
    # Width/Height are 0 when unknown (temporal content, or older indexes)
    print(f"  {page.ImageIdentifier} {page.Width}x{page.Height}")

# Words are keyed by start position in NormalisedFullText; sort them for reading order.
for pos in sorted(text.Words)[:10]:
    w = text.Words[pos]
    page = text.Images[w.Idx].ImageIdentifier
    print(f"{w.ContentRaw!r:20} page={page} xywh={w.X},{w.Y},{w.W},{w.H}")

# A naive search: find a word in the normalised text, then map the hit back to its word.
query = "the"
starts = {w.PosNorm: w for w in text.Words.values()}
hit = text.NormalisedFullText.find(query)
if hit >= 0 and hit in starts:
    w = starts[hit]
    print(f"first '{query}' is on {text.Images[w.Idx].ImageIdentifier} at {w.X},{w.Y}")

ac = ts.AutoComplete()
ac.ParseFromString((folder / "autocomplete.bin").read_bytes())
buckets = {b.Key: list(b.Value) for b in ac.Buckets}
print("autocomplete 'the' ->", buckets.get("the", [])[:5])
```

On a six-page test build of the `b2888193x` ALTO fixture (with made-up Canvas ids and sizes), it prints (trimmed):

```
6 pages, 953 words
  https://example.org/canvas/1 2400x3600
'LIBRARY'            page=https://example.org/canvas/1 xywh=1841,94,401,73
'ANNUAL'             page=https://example.org/canvas/1 xywh=278,462,292,43
first 'the' is on https://example.org/canvas/1 at 1091,463
autocomplete 'the' -> ['the', 'their', 'they', 'these']
```

### JavaScript / TypeScript (tested)

[protobufjs](https://github.com/protobufjs/protobuf.js) loads the `.proto` at runtime, with no code generation:

```bash
npm install protobufjs
```

```js
import { readFileSync } from "node:fs";
import { join } from "node:path";
import protobuf from "protobufjs";

const folder = process.argv[2];
const root = await protobuf.load("textservices.proto"); // path to the schema
const Text = root.lookupType("textservices.Text");
const AutoComplete = root.lookupType("textservices.AutoComplete");

const text = Text.decode(readFileSync(join(folder, "text.bin")));
console.log(`${text.Images.length} pages, ${Object.keys(text.Words).length} words`);

// Map keys arrive as strings; sort numerically for reading order.
const positions = Object.keys(text.Words).map(Number).sort((a, b) => a - b);
for (const pos of positions.slice(0, 3)) {
  const w = text.Words[pos];
  const page = text.Images[w.Idx];
  console.log(`${w.ContentRaw} on ${page.ImageIdentifier} (${page.Width}x${page.Height}) at ${w.X},${w.Y}`);
}

const ac = AutoComplete.decode(readFileSync(join(folder, "autocomplete.bin")));
const buckets = Object.fromEntries(ac.Buckets.map(b => [b.Key, b.Value]));
console.log("autocomplete 'the' ->", buckets["the"]?.slice(0, 5));
```

### Inspecting a file without writing code

```bash
python -m grpc_tools.protoc -I src/TextServices.Core/Models --decode=textservices.Text textservices.proto < text.bin
```

prints the whole message as text. `--decode_raw` works even without the schema.

### Other languages (standard routes, not yet tested against these files)

| Language | Runtime library | Getting types from the schema |
| --- | --- | --- |
| Java / Kotlin | `com.google.protobuf:protobuf-java` | `protoc --java_out=src/main/java textservices.proto` |
| Go | `google.golang.org/protobuf` | `protoc --go_out=. --go_opt=Mtextservices.proto=<your module>/textservices textservices.proto` (the schema has no `go_package`, so map it with `M`) |
| Rust | `prost` | `prost_build::compile_protos(&["textservices.proto"], &["."])` in `build.rs` |
| .NET without our models | `Google.Protobuf` + `Grpc.Tools` | `<Protobuf Include="textservices.proto" GrpcServices="None" />` in the .csproj |

## Interoperability notes

These were checked by decoding protobuf-net-written artefacts with Python's `protobuf` (7.x) and with protobufjs
(7.x), comparing every word against the text it points into, and reading old and new files with old and new
schemas.

- **Missing means default.** Zero, empty strings and empty lists are not written, as in proto3. A reader cannot tell
  an absent value from `0` or `""`.
- **Older and newer files mix safely.** Indexes built before `Image.Width`/`Height` existed read correctly, with both
  as 0. A reader on an older copy of the schema keeps new fields as unknown fields and reads everything else.
- **`Words` is a map, so its order is not guaranteed.** Sort by key for reading order.
- **Positions are UTF-16 code-unit offsets** (C# string indexes). `NormalisedFullText` only ever contains characters
  from the Basic Multilingual Plane, because normalisation drops everything else. So `PosNorm` and `StartCharacter`
  index it correctly in any language. `RawFullText` keeps characters outside the BMP (emoji, for example). In
  languages whose strings are not UTF-16 (Python, Go, Rust), `PosRaw` drifts after the first one, so convert:
  `len(raw.encode("utf-16-le")[:pos_raw * 2].decode("utf-16-le"))` gives the Python index. JavaScript, Java and
  .NET strings are UTF-16 already.
- **Searching needs the same normalisation.** To search `NormalisedFullText`, normalise the query the way
  `Text.Normalise` does. Letters and digits are lowercased and kept. Runs of whitespace become one space.
  Everything else is dropped without a space: `it's` becomes `its`, and `foo-bar` becomes `foobar`.
- **Compare decoded messages, not bytes.** For the word at position 0, protobuf-net omits the map key and other
  libraries write it. Re-encoding a file elsewhere can therefore change its size by 2 bytes, while the decoded
  message is identical.

## How the schema is kept honest

`src/TextServices.Tests/Core/ProtoSchemaTests.cs` has two tests:

- **`PublishedProto_MatchesProtobufNetContracts`** generates the schema from the C# models with protobuf-net's
  `GetSchema`, then compares it with `textservices.proto`, ignoring full-line comments. Any change to a field
  number, type, encoding or name fails it, and the failure message prints the generated schema.
- **`AutoComplete_BucketValues_AreWrittenAsRepeatedString`** proves the one place where protobuf-net's generated
  schema is wrong. protobuf-net 3.2 declares the autocomplete bucket value as a message type `HashSet_String` that
  it never defines. The bytes are an inline `repeated string`. The first test applies that one-line correction
  before comparing.

A failing schema test is a prompt to check the change against the rules below. It is not a chore to silence.

## Rules for changing the models

Files written today will be read by code that doesn't exist yet, in languages we don't control. These rules apply
to every `[ProtoContract]` class in `TextServices.Core/Models`, and to how `ITextStore` writes them.

### Never

1. **Never renumber, reuse or remove a field number.** Old files would decode a field into the wrong slot without
   any error. If a field becomes unused, keep the property and mark it `[Obsolete]`. Its number then stays taken,
   and the published schema still describes old files.
2. **Never change a field's type or encoding.** That includes the C# type (`int` to `long` or `string` to `byte[]`),
   the `DataFormat` (`ZigZag`, `FixedSize`) and the collection shape. `Words` must stay a map keyed by `int`;
   turning it into a `List<Word>` produces data that parses as garbage. The same goes for `Images` becoming a
   dictionary, or the autocomplete values becoming anything but strings.
3. **Never use .NET-specific types in a contract:** `DateTime`, `DateTimeOffset`, `TimeSpan`, `Guid`, `decimal`,
   `object`, `dynamic` or interface-typed members. protobuf-net either rejects them or encodes them with its own
   `bcl.proto` messages, which other languages cannot read without extra work. Use plain types instead: an `int64` of Unix
   milliseconds for a time, a `string` for a GUID or an exact decimal, and a `double` for an approximate number.
4. **Never give a contract member a non-zero default** (`[DefaultValue(5)]`). protobuf-net then *omits* the value 5
   from the file, and every other reader sees 0. proto3 has no custom defaults to rescue it.
5. **Never rely on nullable scalars (`int?`, `bool?`) to carry meaning.** protobuf-net writes a non-null 0 but omits
   null. The schema can only say `int32`, so every other reader sees 0 for both. If "unknown" matters, use an
   explicit sentinel or a separate `bool`, and document it. **The schema test cannot catch this one.**
6. **Never use inheritance (`[ProtoInclude]`) in a contract.** Subtypes become nested fields that other readers
   must unpick by hand. Use composition: a nested `[ProtoContract]` member.
7. **Never change how a file is written** without a new file name. That includes `SerializeWithLengthPrefix`,
   compression, an envelope, several messages in one file, a different root message, or renaming `text.bin` or
   `autocomplete.bin`. **The schema test cannot catch these.**
8. **Never change what a field means.** Examples: coordinates in a different space (image pixels rather than Canvas
   pixels), positions in a different unit (code points or bytes rather than UTF-16 units), a different `Words` key,
   a different `Idx` base, or different normalisation rules. Consumers' code breaks silently. **The schema test
   cannot catch these.**
9. **Never edit `textservices.proto` by hand** except its comments, and never loosen `ProtoSchemaTests` to make it
   pass. Update the schema by pasting the generated output from the test failure. Only the known
   `HashSet_String` correction is allowed, and the test applies it automatically.

### Safe, with care

- **Adding a field** is always safe. Use the next unused number in that message, and a plain type: `int`, `long`,
  `bool`, `string`, `double`, a nested `[ProtoContract]`, or an array, list or dictionary of those. Old files read
  the new field as its default, and old readers ignore it. Update `textservices.proto` from the test output and
  describe the field in this document.
- **Renaming a C# property** doesn't change the bytes, but it renames the field in the schema. That breaks
  consumers' generated code (for example `page.Width` becomes `page.CanvasWidth`). Avoid it, or announce it.
- **Adding an enum** is fine if it has a member with value 0 (proto3 requires one, and missing values read as 0)
  and its member values are never renumbered.
- **A breaking change that is truly needed** gets a new message and a new file name (for example `text.v2.bin`).
  Readers can then tell old from new, and existing files stay readable.

### Checklist for a change to `TextServices.Core/Models` or to how `ITextStore` writes `.bin` files

- [ ] `ProtoSchemaTests` passes, and `textservices.proto` was updated from the generated output
- [ ] No rule under [Never](#never) is broken, including 5, 7 and 8, which no test can catch
- [ ] New fields are described in the tables above
- [ ] After a protobuf-net upgrade, especially a major version, the Python or JavaScript example above still reads a
      freshly built `text.bin` correctly
