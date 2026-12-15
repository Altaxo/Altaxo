# OPJU file structure

## Scope and conventions

An OPJU file is a binary Origin project. Its body combines project metadata, worksheet and matrix datasets, window descriptions and preview images, notes, and the project folder tree. Sections are stored in a defined sequence, although the preview-image table is referenced by an offset and is not in that sequence.

The structures described here are based primarily on format `4.3683` fixtures, with observed differences from 14 corresponding `4.3380` fixtures noted below. These observations do not establish which other versions share either layout. Some fields and opaque metadata blocks remain undocumented; their contents should not be assigned meaning without further evidence. See [Findings.md](../../../../Findings.md) for supporting observations.

Several byte-level conventions recur:

- Many records use a tag, a length, and a payload (TLV-style framing). Tags are generally in the `0x80`–`0xA9` range, but a tag alone does not establish a record's meaning.
- Parent records contain a sub-header followed by nested child records. Their length convention differs from a plain TLV record, and window descriptions use a named form with their own boundary convention.
- Other blocks use variable-length byte counts, fixed markers, or a terminating `0x0A` byte. Text is commonly UTF-8 and often includes a terminating NUL that is included in its byte count.
- Zero-filled runs and separator markers occur between sections and records.

## Overall layout

At a high level, the file is organized as follows:

```text
OPJU header line and root header
Initial project/window metadata and separators
Data-column section
Window section
Notes, results-log, and folder-tree section
Trailing project data, including the preview-image table when present
```

The header line contains the format version and an object count. A seven-byte root header follows it. The initial metadata includes a length-framed description of project/window state; its internal fields are not fully characterized. A preview marker in the early part of the file carries an absolute pointer to the image table. The image data itself is interleaved with window entries, while the table is stored separately, typically later in the file.

`OriginOpjuParser.CheckFile` checks the header line and the presence of the root header without parsing the body. It returns the format version even when the version is not known to the parser, returns an empty version for an invalid header, and restores the file stream's original position. A successful check does not validate the rest of the file.

The data-column section, window section, and notes/folder section follow one another. Each has a recognizable boundary marker. The window section uses the same seven-byte zero/`0x0A` marker at its beginning and end; the notes/folder section has its own eight-byte header and terminator. The file may also contain trailing bytes after the tree and image table.

## Data-column section

The data-column section contains the serialized datasets for worksheet columns and matrix sheets. It begins after the initial project metadata and ends at a seven-byte section marker. A project with no datasets has an empty section bounded by that marker. Datasets occur sequentially, with zero padding permitted between them.

### Dataset descriptions and column types

Each dataset begins with a bounded parent description followed by a value-block envelope. The parent groups child records describing the element width, data type, dataset name, and additional properties. Dataset names are read as UTF-8 first. A legacy name made of ASCII bytes and `DF` is also supported, with `DF` decoded as `ß`. When the worksheet designation omits the trailing legacy `ß`, the parser can match it to an unmatched dataset without changing the stored dataset name. Worksheet names conventionally combine book and column identifiers, with an optional `@` plus a one-based sheet number; matrix dataset names identify their matrix. A worksheet dataset's parent identifies its value type and physical element width, while the sheet's column designation separately identifies its displayed value type and formatting. Neither meaning is determined by a tag in isolation.

Common displayed worksheet types include Numeric, Text, Time, Date, Month, Day, TextNumeric, Binary, and Color. Type codes in the column designation include `01` Text, `02` Time, `03` Date, `04` Month, `05` Day, and `09` TextNumeric; Numeric is commonly the default when no such type code is present. A two-byte type specification combines the type code as its high byte with a format code as its low byte. For example, `0x0200` is the default `HH:mm` time format and `0x020A` is `HH:mm:ss,###`. Numeric designations can also specify formats such as scientific, engineering, or decimal-with-marks. Time and date format codes affect presentation, not the underlying numeric storage. In established datasets, time values use double-precision day fractions and can exceed one day; date values use a day-count scale with `2440587` at 1970-01-01. User-defined formats and some extended descriptors are only partially characterized. Binary and Color designations occur, but their value encodings are not established here.

The following physical dataset encodings are established for the common numeric and text forms. The base/subtype descriptor and width together identify the representation; widths are bytes per stored value, except that Text and TextNumeric use their own variable encodings.

| Physical type | Descriptor and element width | Value representation |
|---|---|---|
| Double | Width 8; base `0x01` or `0x10` with subtype `0x40`–`0x6F`, an observed base-less subtype `0x50`/`0x60`, or base `0x01` with subtype `0x70` in `4.3380` | Compressed IEEE 754 binary64 values, in runs |
| Single | Base type `0x03`, subtype `0x04`, width 4 | IEEE 754 binary32 values, little-endian, in runs |
| Complex | Base type `0x01`, subtype `0x10`, width 16 | Interleaved real and imaginary binary64 components |
| Signed/unsigned 32-bit integer | Base type `0x01`, subtype `0x04`, width 4 | Variable-length integer; signed values use zigzag encoding |
| Signed/unsigned 16-bit integer | Base type `0x03`, subtype `0x02`, width 2 | Two-byte little-endian integer |
| Signed/unsigned 8-bit integer | Base type `0x21`, subtype `0x01`, width 1 | One raw byte |
| Text | Base type `0x20` or `0x21`, subtype whose low nibble is `0`, width is the text capacity (`0x32` in the fixture corpus) | One byte-length-prefixed UTF-8 string per row |
| TextNumeric | Base type `0x20`, `0x21`, or `0x30`, subtype whose low nibble is `1` (observed `0x61`, `0x41`); width `0x0A` in the fixture corpus, otherwise the text capacity | Inline numbers and strings, the strings being references into a compressed string pool or written into the block |

Unsigned integer datasets carry an extended width descriptor. For signed 32-bit values, the variable-length integer is zigzag-decoded; unsigned values use the unsigned value directly. The observed one- and two-byte integer forms are interpreted as signed or unsigned according to the dataset descriptor. Integer zeroes after a known populated extent can represent empty padding, but zeroes elsewhere remain numeric zero values.

### Value-block framing and runs

The 24-byte envelope precedes a single `0x0A` introducer. Its eight-byte count field gives the encoded block length when present; the repeated-byte filler `0x22` means that no length is supplied. The value block consists of a kind byte (`0x05` for column data, with `0x04` also occurring in TextNumeric contexts), a variable-length item count, and the encoded rows. The item count is an unsigned little-endian base-128 integer: seven payload bits per byte, least-significant group first, with the high bit set on all but the final byte. It represents the encoded capacity, which can include empty trailing rows.

For run-encoded numeric values, a variable-length control `c` gives the number of rows: even `c` repeats one stored value `c/2` times; odd `c` introduces `c/2 + 1` literal values. Text rows instead have one length byte per row (less than `0x80`) followed by that many UTF-8 bytes; length zero is an empty string.

- **Single precision:** each run stores one four-byte value when repeated, or four bytes per row in a literal run. After an established populated-row extent, zero-valued storage represents empty padding rather than numeric zero.
- **Double precision:** a repeated value uses a compact marker that states how many high-order bytes of its IEEE 754 representation follow; the stored bytes are most-significant first. Marker `0x65` represents an empty value. A literal run begins with `0x0C`; each row is represented by a compact XOR difference from a prediction. A packed pair byte supplies two row codes, low nibble first; each code selects the predictor and the number of difference bytes. A special very small double bit pattern can also represent an empty cell.
- **Integers:** repeated runs store one integer and literal runs store each integer. Width 1 uses one byte, width 2 uses little-endian bytes, and width 4 uses a base-128 variable-length integer. Signed 32-bit values use zigzag encoding; unsigned values use ordinary unsigned encoding.
- **Complex values:** each row has a real and imaginary component. Repeated runs store a compact pair of doubles; literal runs encode both components in one double-prediction stream in real/imaginary order. An empty complex run is marked by `0x65 0x64` after its row control.
- **TextNumeric:** a standalone number begins `00 00` and is followed by a compact double. A standalone string begins `01 00` and carries either a reference or, without a string pool, the string itself. `FF FF` introduces a row group, followed by its row count and a kind byte: kind zero contains numeric runs, kind one contains string runs. The block ends with `CE FA`.

A TextNumeric string pool follows the block in a length-prefixed record. It identifies itself as `_MSER_STRINGS_PSET`, carries a decompressed-size field, and contains a raw LZ4 block. The pool can stand alone or follow a `SYSTEM` or `_Storage_Cell_Ref_Data_` property set in the same record. The cell-reference set has a variable-length byte count followed by `00` and that many opaque bytes; the next set starts immediately afterward. The decompressed structure gives the UTF-8 string-region length and string count, then NUL-terminated strings. References are one-based byte offsets into this decompressed region, not string ordinals. Other value-block envelopes are followed by tag-dependent short records and zero spacers.

Whether the string runs hold references is decided by the presence of that pool, not by the cell-reference set, which also occurs together with a pool. A column without a pool writes every string of a string run into the block, framed exactly like a Text row: one length byte below `0x80` and that many UTF-8 bytes, length zero being blank. The repeated and literal run controls stay the same. Because the envelope states the block length, the records behind the block are readable before the block is walked, which is how the parser learns whether a pool exists before it frames the items.

## Window section

The window section follows the data-column section. It contains zero or more ordinary window entries and is closed by the seven-byte section marker. Ordinary windows include worksheets, matrices, and graphs. Notes have a separate representation and do not appear as ordinary window descriptions.

An ordinary window entry has this general structure:

```text
Window description
Window area: length-prefixed metadata and, where applicable, sheet information
PNG preview image
0x0A image terminator
```

A window description is a named parent-like record. Its counted short-name field can also contain opaque metadata after a NUL terminator. Child records start after the full counted field, not after the NUL. An application or template marker in the children distinguishes worksheets, matrices, and graphs:

| Window kind | Observed application marker |
|---|---|
| Worksheet | `0x83` record ending in `ORIGIN`, with prefix `05 00 04 00` |
| Matrix | `0x83` record ending in `ORIGIN`, with prefix `04 00 03 00` |
| Graph | `0x81` record whose payload is `ORIGIN` |

Creation/modification dates and other properties may also occur among the children. Date values are stored as day counts in the observed Julian-style scale; the stored values do not encode a time zone. Some child or trailing bytes remain opaque.

The window area starts immediately after the description. In `4.3683`, a length-prefixed block precedes the length-prefixed window long name and comment; in `4.3380`, an `8F` marker introduces the text block instead. The long name and comment are separated by CRLF, and a zero-length text block can represent the absence of both. Further length-prefixed blocks may carry other window metadata. The associated preview image marks the end of the area.

### Worksheet windows

A worksheet window contains one or more sheet descriptions. Each sheet description supplies its sheet number, declared column count, and sheet name. Worksheet dataset names associate column values with their book and optional sheet; the window-area descriptions provide the sheet names and column designations. The designations contain a column ordinal, row-related metadata, short name, displayed value type, and supported formatting information. Some `4.3380` column designations use flag `02`. The observed `4.3683` flag-`01` designations can occur in a different order from their datasets; the short names associate them without moving values to a different column.

Page settings are stored before the designations. In the observed compressed layout, the `_LGS2` parent is followed by `A9 00`, an `80 12` TLV, and `81` followed by the base-128 uncompressed and compressed lengths. The raw LZ4 bytes occupy exactly the compressed length and are followed by three zero bytes. The parser preserves this block as a `WorksheetLayoutSettingsRecord` without decoding its contents.

Behind a compressed page, the records up to the page trailer are ordinary TLV records. The run begins with the pair `92 00` and `80 12 <18 bytes>`, and the payload of the record that closes it ends with `FF AB 11 02 F7 01`. The parser walks the run from that pair and emits every record whose single length byte keeps it in front of the separator, so the `PageTrailer` begins where the framing breaks: the 23-byte trailer `0F 01 00 07 42 FF FF FF FF 0A 00 21 01 FF 01 00 2F 01 00 01 00 39 50` in 287 of the 288 corpus page sections that hold a compressed page and a trailer, and one byte longer in `RepresentationOfNaN.opju`. Page sections that are not compressed — all of them in `4.3380`, plus the first worksheet of `TwoWorksheets.opju` — are still matched against the 29-byte constant, whose first six bytes are the payload tail of the last TLV record of the compressed layout. In the two `Daten` sheets, the parser emits a `__WIOTN` parent, two TLVs (`92 00` and `80 12` with its payload), a `PageTrailer`, and the separator as separate records before the first designation.

The same group introduces a page section that the window-area code does not read — the page sections of matrix windows and the settings blocks between the page elements of a window. There the group is framed while the gaps between the records are filled: the run starts only at the zero-length anchor `92 00` (worksheet page section) or `A9 00` (matrix page section), reads records whose single length byte is below `0x80`, stops before a record whose length byte starts a multi-byte base-128 length and before a position that is accepted as a candidate parent record, and frames the zero bytes and `0A` markers behind the last record as the separator. An observed graph settings form following `92 00` and an `80 11` settings record contains `81`, base-128 uncompressed and compressed lengths, raw LZ4 bytes, and three zero bytes. After validating the LZ4 block, the scanner retains it as a `GraphCompressedSettingsRecord` and the zeros as filler. Other page section data remains unrecognized.

A six-byte `0xBF` run marks the end of the designation's child metadata. After the parent boundary stands the tag byte of the long name field, observed as `9A`, `A2` or `99`. It is within the TLV tag range, but the field is framed by the variable-length byte counts behind the tag rather than by a single length byte, so the parser retains the tag as a `LongNameFieldTagRecord`. Three variable-length-prefixed records follow. The middle record carries the length-prefixed, NUL-terminated long name, unit, and comment; the other two records are retained without interpretation. Empty records have no trailing `0A`. Five runs of `00 00 00 00 00 0A` close the sheet's column list. A worksheet can continue with another sheet before the preview image; these separators do not close the enclosing window section.

Formula columns can use dataset descriptor `CA 11` and designation marker `82 02 08 01`. For the observed formula entries, the parser matches the column name in the same sheet's page area and decodes the length-prefixed UTF-8 expression into `SpreadColumn.Formula` (also available as `Command`). The page area remains preserved as raw bytes, and other formula entry forms are not established. When a sheet has sparkline graphics, its name is followed by `0A 00` and a variable-length block beginning `01 23 XFTHEME_SPARKLINES`, terminated by `0A`. The parser preserves this block as raw bytes; it does not interpret the sparkline settings.

In the observed `4.3380` worksheet and matrix sheet descriptions, the name prefix `94 04 FF FF 01` ends at the parent boundary; the following `00` lies outside it, immediately before the name length and name. The usual `4.3683` name tag (`A4` or `A6`) is absent.

### Matrix windows

A matrix window owns matrix datasets rather than worksheet columns. Its window area may contain a matrix-sheet description with a name and declared column count, followed by matrix coordinates named `X1`, `X2`, `Y1`, and `Y2`. After a coordinate's `91 02 <name>` marker, the observed prefix is `A6 01 28 90 00 80` in `4.3380` and `A6 01 28 94 01 FF 92 00 80` in `4.3683`; the subsequent value encoding is shared. Matrix dataset values are laid out in row-major order in the established forms; the dataset item count and sheet column count together determine the matrix dimensions. Some matrix windows have no explicit matrix-sheet description, so a sheet name is not always present.

### Graph windows

A graph window is identified by its graph-form `ORIGIN` marker. Its description can carry creation/modification times and other graph properties. It does not use worksheet column designations or the matrix coordinate layout; its associated preview image is still part of the ordinary window sequence.

### Notes windows

Notes are a distinct window kind, but they do not have ordinary window descriptions or preview images. Their name, note text, and folder association are represented in the later notes/folder section, described below.

## Preview-image table

The early preview marker uses TLV tag `84` in `4.3380` and `81` in `4.3683` and contains an eight-byte little-endian absolute offset to the image table. A zero offset indicates that no table is present. When present, the table has a 16-byte header followed by one 16-byte entry for each image:

| Table offset | Field |
|---:|---|
| `0` | Image count (`uint64`, little-endian) |
| `8` | Four reserved bytes, zero in observed files |
| `12` | Byte length of the entries (`uint32`, little-endian) |
| `16 + 16*i` | Absolute file offset of image *i* (`uint64`, little-endian) |
| `24 + 16*i` | Length of image *i* (`uint64`, little-endian) |

Each entry spans a complete PNG image, including its PNG signature and IEND chunk. Table entries need not be listed in file order. The preview images themselves appear in window order, with one image closing each ordinary window entry. Projects containing only notes or folders can have a zero image-table pointer and no preview images.

## Notes and folder section

The notes/folder section follows the window section, possibly after separator runs. Its overall structure is:

```text
Section header
Zero or more note entries
Results-log entry
Section terminator
Length-bounded project tree
```

A note entry is not a normal window description. Its description begins with `0x01`; the final byte counted by that description identifies the following name record (`0x93`, `0x96`, or the additionally observed `0xB5`). The name and note text are length-prefixed, NUL-terminated UTF-8 runs closed by `0x0A`. The text combines the note window's long name, comment, and note content. A fixed closing block terminates each note entry.

A project with no note windows can still have this section. Named settings such as `PAGE_NOCLICK` may precede its header; each is framed as a name, `0A`, eight value bytes, and `0A`.

The results-log entry follows any note entries. Its ordinary description begins with `0x9D` and ends in `A5` in `4.3380` or `B5` in `4.3683`. The compressed variant starts with `80 16 98 01 01 81 10`, followed by 16 identifier bytes and `B5`. After the usual length-prefixed `ResultsLog` name, this variant stores a 32-bit little-endian body length, `0A`, a body consisting of the 32-bit decompressed length and raw LZ4 bytes, and a closing `0A`. The decoded UTF-8 text ends in a NUL. The section terminator follows the results log.

The project tree begins with a 32-bit little-endian byte count, then `0x0A` and the marker `80 06 04 DE 36 10 03 89`. The count uses the tree's native convention, which includes the marker byte following the length field. The tree contains a root entry for the project and recursively nested folder entries.

A folder entry has this general layout:

```text
80 <header-length> <folder header and identifiers> 00
<uint32 name-byte-count> 0A <UTF-8 folder name and NUL>
<folder marker>
<properties-byte-count> [<properties bytes> 0A]
<entries marker, 4.3683 only>
<file-count byte> <file entries>
<subfolder-count byte> <nested folder entries>
```

The folder name's 32-bit little-endian byte count includes its terminating NUL. The name bytes are UTF-8; the `0x0A` immediately before them is a delimiter, not part of the name. The folder marker is `0A 02 07 01 47 C0 11 01 01 9C 0A` in `4.3380` and `0A 04 07 01 47 C0 11 01 01 9C 0A` in `4.3683`. A nonempty properties block has its own variable-length count and closes with `0x0A`; a zero count has no properties payload or closing delimiter. In `4.3683` the properties block is followed by the entries marker `04 A1 01 64 80 0A 02 75 62 0A`; in the observed `4.3380` files, the counts follow the properties directly. The root entry names the project but is not itself a visible folder path. Each child folder's path is its parent's path, a backslash, and the child's name.

The file-count and subfolder-count bytes encode twice the number of entries that follow. A file entry is framed by a zero byte, a value record, and a closing zero byte. Supported value records identify a zero-based ordinary-window ordinal or indicate a notes window. Ordinary-window ordinals refer to the order of window descriptions in the file, not dataset creation or folder traversal order. Notes file entries have no explicit ordinal; their positions are inferred from the unused window ordinals. Empty folders can be represented with no file entries and no subfolders.

## Boundaries and unresolved areas

The section and record boundaries described above are supported by the observed format. Not every field inside the initial project metadata, window children, page settings, or folder properties is understood. Some dataset value encodings and extended formatting descriptors are also only partially characterized. Such content is best treated as opaque unless its framing and meaning are independently established.
