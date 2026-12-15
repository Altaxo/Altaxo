#region Copyright

/////////////////////////////////////////////////////////////////////////////
//    Altaxo:  a data processing and data plotting program
//    Copyright (C) 2002-2026 Dr. Dirk Lellinger
//
//    This program is free software; you can redistribute it and/or modify
//    it under the terms of the GNU General Public License as published by
//    the Free Software Foundation; either version 2 of the License, or
//    (at your option) any later version.
//
//    This program is distributed in the hope that it will be useful,
//    but WITHOUT ANY WARRANTY; without even the implied warranty of
//    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//    GNU General Public License for more details.
//
//    You should have received a copy of the GNU General Public License
//    along with this program; if not, write to the Free Software
//    Foundation, Inc., 675 Mass Ave, Cambridge, MA 02139, USA.
//
/////////////////////////////////////////////////////////////////////////////

#endregion Copyright

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Altaxo.Serialization.Origin.Opju
{
  public partial class OriginOpjuParser
  {
    /// <summary>Common base record for parsed data from an OPJU project file.</summary>
    public abstract record IRecord
    {
      /// <summary>Gets the byte offset from the beginning of the file.</summary>
      public required int Offset { get; init; }

      /// <summary>
      /// The offset of the next record.
      /// </summary>
      public abstract int NextOffset { get; }

      /// <summary>Gets the raw bytes represented by this record.</summary>
      public required ReadOnlyMemory<byte> Payload { get; init; }

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public virtual void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: {IntermediateDump} {BitConverter.ToString(Payload.Span[..Math.Min(16, Payload.Length)].ToArray()).Replace('-', ' ')}");

        if (Payload.Length > 16)
        {
          for (int i = 16; i < Payload.Length; i += 16)
          {
            var length = Math.Min(16, Payload.Length - i);
            writer.WriteLine($"          {Offset + i:X8}: {BitConverter.ToString(Payload.Span.Slice(i, length).ToArray()).Replace('-', ' ')}");
          }
        }
      }

      /// <summary>Writes the record payload to the specified writer as offset-prefixed hexadecimal bytes.</summary>
      /// <param name="writer">The writer that receives the payload dump.</param>
      public virtual void DumpPayload(TextWriter writer)
      {
        for (int i = 0; i < Payload.Length; i += 16)
        {
          var length = Math.Min(16, Payload.Length - i);
          writer.WriteLine($"          {Offset + i:X8}: {BitConverter.ToString(Payload.Span.Slice(i, length).ToArray()).Replace('-', ' ')}");
        }
      }

      /// <summary>
      /// Gets a descriptions string for this record (name, sometimes tag length etc.)
      /// </summary>
      public virtual string IntermediateDump => this.GetType().Name;

    }

    /// <summary>A candidate length-prefixed value in the project stream.</summary>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record TLVRecord : IRecord
    {
      /// <summary>Gets the tag byte that identifies this TLV record.</summary>
      public required byte Tag { get; init; }

      /// <summary>Gets a one-line view of the tag, length and first payload bytes for the debugger.</summary>
      private string DebuggerDisplay => $"TLV Offs={Offset:X}, Tag={Tag:X2}, L={Payload.Length:X2}, C={Text ?? BitConverter.ToString(Payload.Span[..Math.Min(Payload.Length, 16)].ToArray()).Replace('-', ' ')}";

      /// <summary>Gets the payload as ASCII text when every byte is printable; otherwise, null.</summary>
      public string Text
      {
        get
        {
          var bytes = Payload.Span;
          if (bytes.IsEmpty)
            return null;
          foreach (var b in bytes)
            if (b < 0x20 || b >= 0x7f)
              return null;
          return Encoding.UTF8.GetString(bytes); // to be proven: is ASCII the right encoding? A better candidate would be UTF8
        }
      }
      /// <inheritdoc/>
      /// <remarks>For a plain record the end is the end of the payload. A record whose length byte does not count
      /// its payload exactly overrides this, see <see cref="ParentRecord.NextOffset"/>.</remarks>
      public override int NextOffset => Offset + 2 + Payload.Length;

      /// <summary>
      /// Dumps the content to the specified writer for debugging and for the AI.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.Write($"{Offset:X8}: TLV Tag={Tag:X2} Len={Payload.Length:X2} Content={BitConverter.ToString(Payload.Span[..Math.Min(14, Payload.Length)].ToArray()).Replace('-', ' ')}");

        for (int i = 14; i < Payload.Length; i += 16)
        {
          var length = Math.Min(16, Payload.Length - i);
          writer.WriteLine();
          // The payload begins behind the tag and the length byte, so its offset is two behind the offset of the record.
          writer.Write($"          {Offset + 2 + i:X8}: {BitConverter.ToString(Payload.Span.Slice(i, length).ToArray()).Replace('-', ' ')}");
        }

        if (Text is not null)
          writer.Write($" (\"{Text}\")");
        writer.WriteLine();
      }
    }

    /// <summary>A TLV record whose tag consists of two bytes and whose length is stored in one byte.</summary>
    public record TwoByteTLVRecord : TLVRecord
    {
      /// <summary>Gets the second byte of the two-byte tag.</summary>
      public required byte SecondTag { get; init; }

      /// <inheritdoc/>
      public override int NextOffset => Offset + 3 + Payload.Length;

      /// <inheritdoc/>
      public override void Dump(TextWriter writer)
      {
        writer.Write($"{Offset:X8}: TLV Tag={Tag:X2} {SecondTag:X2} Len={Payload.Length:X2} Content={BitConverter.ToString(Payload.Span[..Math.Min(14, Payload.Length)].ToArray()).Replace('-', ' ')}");

        for (int i = 14; i < Payload.Length; i += 16)
        {
          var length = Math.Min(16, Payload.Length - i);
          writer.WriteLine();
          writer.Write($"          {Offset + 3 + i:X8}: {BitConverter.ToString(Payload.Span.Slice(i, length).ToArray()).Replace('-', ' ')}");
        }

        if (Text is not null)
          writer.Write($" (\"{Text}\")");
        writer.WriteLine();
      }
    }

    /// <summary>A candidate value record that is written without its length byte, i.e. whose content begins directly behind its tag.</summary>
    /// <remarks>
    /// Such a record is only recognized when the length of its content is known from the corpus, see
    /// <see cref="ParentRecord.ReadParts"/>. Since it has no length byte, it ends one byte earlier than a plain record
    /// holding the same payload.
    /// </remarks>
    public record ImplicitLengthTLVRecord : TLVRecord
    {
      /// <inheritdoc/>
      /// <remarks>The content begins directly behind the tag byte, so the record ends one byte earlier than a plain
      /// record holding the same payload.</remarks>
      public override int NextOffset => Offset + 1 + Payload.Length;

      /// <inheritdoc/>
      public override void Dump(TextWriter writer)
      {
        writer.Write($"{Offset:X8}: TLV Tag={Tag:X2} Content={BitConverter.ToString(Payload.Span[..Payload.Length].ToArray()).Replace('-', ' ')} (without length byte)");

        if (Text is not null)
          writer.Write($" (\"{Text}\")");
        writer.WriteLine();
      }
    }

    /// <summary>A dates record with a three-byte repeated prefix and a literal remainder.</summary>
    public record RepeatedPrefixDatesRecord : TLVRecord
    {
      /// <inheritdoc/>
      public override int NextOffset => Offset + 1 + Payload.Length;

      /// <summary>Expands the recorded prefix and literal bytes into the two date values.</summary>
      internal byte[] DecodeDates()
      {
        var encoded = Payload.Span;
        var decoded = new byte[16];
        decoded.AsSpan(0, 3).Fill(encoded[1]);
        encoded.Slice(3, 13).CopyTo(decoded.AsSpan(3));
        return decoded;
      }

      /// <inheritdoc/>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: TLV Tag={Tag:X2} Content={BitConverter.ToString(Payload.ToArray()).Replace('-', ' ')} (repeated-prefix dates)");
      }
    }

    /// <summary>A TLV tag byte that introduces a field whose content is not framed by a single length byte.</summary>
    /// <remarks>
    /// The long name field of a column designation begins with such a tag. The byte behind the tag is the first byte
    /// count of a variable length prefixed record, not the byte count of the tagged field, so only the tag itself is a
    /// framed unit. The payload holds the tag byte, which keeps the records an exact partition of the file bytes.
    /// </remarks>
    public record LongNameFieldTagRecord : TLVRecord
    {
      /// <inheritdoc/>
      /// <remarks>The payload is the tag byte, so the record ends directly behind the tag.</remarks>
      public override int NextOffset => Offset + 1;

      /// <inheritdoc/>
      /// <remarks>The tag is written instead of a payload, because the payload of this record is the tag byte.</remarks>
      public override void Dump(TextWriter writer) =>
          writer.WriteLine($"{Offset:X8}: TLV Tag={Tag:X2} Long name field, content framed by the variable length byte counts behind the tag");
    }

    /// <summary>A region that could not be interpreted as candidate value records.</summary>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record UnknownRegionRecord : IRecord
    {
      /// <summary>Gets a one-line view of the length and first payload bytes for the debugger.</summary>
      private string DebuggerDisplay => $"{this.GetType().Name} Offs={Offset:X}, L={Payload.Length:X}, C={BitConverter.ToString(Payload.Span[..Math.Min(Payload.Length, 8)].ToArray()).Replace('-', ' ')}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Payload.Length;
    }

    /// <summary>A separator region containing the 0x0A record marker.</summary>
    public record Separator000ARecord : UnknownRegionRecord
    {
    }

    /// <summary>The unresolved four-byte prefix preceding an observed graph property block.</summary>
    public record GraphPropertyBlockPrefixRecord : UnknownRegionRecord
    {
    }

    /// <summary>A region which is used for padding.</summary>
    public record PaddingRecord : UnknownRegionRecord
    {
    }

    /// <summary>A region consisting of zero-byte filler.</summary>
    public record ZeroBytesFillerRecord : UnknownRegionRecord
    {
    }

    /// <summary>
    /// The two byte breaker <c>C0 FF</c>, <c>C1 FF</c> or <c>BF BF</c> that interrupts the run of child records of a
    /// parent record, see <see cref="ParentRecord.ReadParts"/>.
    /// </summary>
    public record TwoByteBreakerRecord : UnknownRegionRecord
    {
    }

    /// <summary>
    /// A run of bytes that is introduced by its own byte count and that stands directly behind a two byte breaker,
    /// e.g. <c>05 3C 03 00 00 11</c> for a five byte run. The payload includes the introducing byte count, so that the
    /// child records stay an exact partition of the parent record's content.
    /// </summary>
    public record ByteCountedRunRecord : UnknownRegionRecord
    {
    }

    /// <summary>
    /// A value block, i.e. the data of a dataset, with a proven boundary.
    /// </summary>
    /// <remarks>
    /// The boundary is proven either by the byte count the envelope of the block announces or - when the envelope
    /// holds the filler <c>0x2222222222222222</c> instead - by walking the items of the block, see
    /// <see cref="WalkValueBlockItems"/>. The record starts at the 0x0A byte that introduces the block, so that the
    /// record list stays an exact partition of the body.
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record ValueBlockRecord() : IRecord
    {
      /// <summary>Gets the descriptor for values stored in the block.</summary>
      public required ValueBlockItemDescriptor Item { get; init; }
      /// <summary>Gets the number of items stored in the block.</summary>
      public required uint ItemCount { get; init; }

      /// <summary>Gets whether the records behind the block carry the string pool of the column. A text/numeric
      /// block of a column without such a pool writes its strings into the block itself instead of referencing
      /// them.</summary>
      public bool HasStringPool { get; init; } = true;

      /// <summary>Gets a one-line view of the item type and the item count for the debugger.</summary>
      private string DebuggerDisplay => $"VALUEBLOCK Offs={Offset:X}, L={Payload.Length:X}, Items={Item.ItemType}, Count={ItemCount}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Payload.Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: VALUEBLOCK Items={Item.ItemType} Count={ItemCount} Length={Payload.Length:X} Content=");
        DumpPayload(writer);
      }
    }

    /// <summary>The project header bytes preceding the sequential body records.</summary>
    public record ProjectHeaderRecord : UnknownRegionRecord
    {

    }

    /// <summary>The record containing the absolute offset of the preview-image table.</summary>
    public record ImageTableOffsetRecord : UnknownRegionRecord
    {

    }

    /// <summary>
    /// The index that lists the preview images of the project.
    /// </summary>
    /// <remarks>
    /// The record holds the whole table: the 16 byte header with the number of images and the byte count of the
    /// entries, followed by one 16 byte entry per image. The images themselves do not stand inside the table; they
    /// are reported as <see cref="PngRecord"/>.
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record ImageTableRecord : IRecord
    {
      /// <summary>Gets the number of preview images listed in the table.</summary>
      public required int ImageCount { get; init; }

      /// <summary>Gets a one-line view of the image count and the length for the debugger.</summary>
      private string DebuggerDisplay => $"IMGTBL Offs={Offset:X}, L={Payload.Length:X}, Images={ImageCount}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Payload.Length;

      /// <summary>Gets the length of the image table in bytes.</summary>
      public int Length => Payload.Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: IMGTBL Images={ImageCount} Length={Payload.Length:X} Content={BitConverter.ToString(Payload.Span[..Math.Min(16, Payload.Length)].ToArray()).Replace('-', ' ')}");
      }
    }

    /// <summary>
    /// A PNG image stored in the project, located by an entry of the image table.
    /// </summary>
    /// <remarks>
    /// The payload is a complete PNG image from its signature to the end of its IEND chunk, so it can be written
    /// to a file as it is.
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record PngRecord() : IRecord
    {
      /// <summary>Gets a one-line view of the length of the image for the debugger.</summary>
      private string DebuggerDisplay => $"PNG Offs={Offset:X}, L={Payload.Length:X}";

      /// <summary>Gets the length of the image in bytes.</summary>
      public int Length => Payload.Length;

      /// <inheritdoc/>
      public override int NextOffset => Offset + Payload.Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: PNG Length={Payload.Length:X} Content={BitConverter.ToString(Payload.Span[..Math.Min(16, Payload.Length)].ToArray()).Replace('-', ' ')}");
      }
    }



    /// <summary>
    /// Represents a record whose length is stored as a 32-bit integer. The record has the shape
    /// <c>&lt;int32-length&gt; 0x0A &lt;length&gt; x bytes 0x0A</c>.
    /// When the length is 0, the record is <c>00 00 00 00 0A</c> without a trailing <c>0x0A</c>.
    /// </summary>
    public record Int32LengthRecord : IRecord
    {
      /// <summary>Gets the length of the complete record in bytes.</summary>
      public required int Length { get; init; }

      /// <summary>Gets a one-line view of the length and first payload bytes for the debugger.</summary>
      private string DebuggerDisplay => $"ILB Offs={Offset:X}, L={Length:X}, C={BitConverter.ToString(Payload.Span[..Math.Min(Payload.Length, 8)].ToArray()).Replace('-', ' ')}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: {this.GetType().Name} {BitConverter.ToString(Payload.Span[..Math.Min(16, Payload.Length)].ToArray()).Replace('-', ' ')}");

        if (Payload.Length > 16)
        {
          for (int i = 16; i < Payload.Length; i += 16)
          {
            var length = Math.Min(16, Payload.Length - i);
            writer.WriteLine($"          {Offset + i:X8}: {BitConverter.ToString(Payload.Span.Slice(i, length).ToArray()).Replace('-', ' ')}");
          }
        }
      }
    }

    /// <summary>
    /// A parent record: a TLV record whose payload is a sub-header followed by a run of child records.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A parent record is a TLV record whose payload is not opaque: the payload is a short sub-header followed by
    /// the bytes of the child records. The child records belong to this record, they are not entries of the record
    /// list the scanner produces. The parent therefore covers the whole span of its content, which keeps that list
    /// an exact partition of the body.
    /// </para>
    /// <para>
    /// A parent record is framed differently from a plain candidate record: its length counts one byte more than its
    /// payload, so its content ends at <c>Offset + 1 + DeclaredLength</c> and not at
    /// <c>Offset + 2 + DeclaredLength</c>. Reading such a record with the plain rule therefore shifts the byte
    /// behind the record into the record and hides the start of the following record. That is why
    /// <see cref="NextOffset"/> returns <see cref="ContentEnd"/> instead of the end of a plain record that has the
    /// same length byte. The window description is the only known parent record that does not do so: its length counts
    /// its content exactly, i.e. it occupies one byte more than the rule above announces, see
    /// <see cref="WindowRecord.Read"/>.
    /// </para>
    /// <para>
    /// The sub-header is introduced by its own byte count, e.g. <c>03 00 00 01</c> for a three byte sub-header or
    /// <c>01 10</c> for a one byte sub-header; the child records start immediately behind it. The sub-header is absent
    /// when the first byte of the payload is a valid tag.
    /// </para>
    /// <para>
    /// The run of child records is interrupted by two byte breakers, i.e. by <c>C0 FF</c>, <c>C1 FF</c> or <c>BF BF</c>.
    /// Behind a breaker there can stand another breaker, a run of bytes introduced by its own byte count (with a byte
    /// count below 0x80), or an ordinary child record.
    /// </para>
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record ParentRecord() : TLVRecord
    {
      /// <summary>Gets the bytes between the length and the first child record.</summary>
      public required ReadOnlyMemory<byte> SubHeader { get; init; }

      /// <summary>Gets the offset immediately after the parent record's content.</summary>
      public required int ContentEnd { get; init; }

      /// <summary>Gets the child records and intervening byte regions in file order.</summary>
      public required IReadOnlyList<IRecord> Children { get; init; }


      /// <summary>Gets a one-line view of the declared length and the child count for the debugger.</summary>
      private string DebuggerDisplay => $"PAR Offs={Offset:X}, Tag={Tag:X2}, L={DeclaredLength:X2}, End={ContentEnd:X}, Children={Children.Count}";

      /// <summary>The length the record declares in its length field. For an unnamed parent record this is one byte
      /// more than the length of its content; a window description declares the length of its content exactly.</summary>
      public required int DeclaredLength { get; init; }

      /// <summary>The bytes of the length field as they stand in the file. A record that is framed without a length
      /// field of its own holds none.</summary>
      public required ReadOnlyMemory<byte> LengthBytes { get; init; }

      /// <summary>The length as it is dumped: the bytes of a multi byte length field with the decoded value behind
      /// them, or the decoded value alone when the field is a single byte.</summary>
      protected string LengthDescription =>
        LengthBytes.Length > 1 ? $"{ToHex(LengthBytes.Span)} ({DeclaredLength:X})" : $"{DeclaredLength:X2}";

      /// <summary>The heading the field in front of the child records is dumped under.</summary>
      protected virtual string SubHeaderHeading => "SubHeader";

      /// <summary>The offset of the first child record, i.e. the offset directly behind the sub-header.</summary>
      public int FirstChildOffset => ContentEnd - Payload.Length + SubHeader.Length;

      /// <inheritdoc/>
      /// <remarks>The length of a parent record counts one byte more than its payload, so the record behind
      /// the parent starts at the content end and not at the end of a plain record with the same length byte.</remarks>
      public override int NextOffset => ContentEnd;

      /// <summary>
      /// Dumps the record, the field in front of its child records and, indented below it, its child records.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: PARENT Tag={Tag:X2} Len={LengthDescription} Children={Children.Count}");
        DumpSubHeader(writer);
        foreach (var child in Children)
          DumpNested(writer, child, NestedIndent);
      }

      /// <summary>Writes the field in front of the child records as an indented line of its own, introduced by its offset.</summary>
      /// <param name="writer">The writer.</param>
      protected void DumpSubHeader(TextWriter writer)
      {
        if (!SubHeader.IsEmpty)
          writer.WriteLine($"{NestedIndent}{ContentEnd - Payload.Length:X8}: {SubHeaderHeading}={ToHex(SubHeader.Span)}");
      }


      /// <summary>Reads a parent record together with its child records and returns it.</summary>
      /// <param name="data">The complete project bytes.</param>
      /// <param name="offset">The byte offset of the parent record.</param>
      /// <param name="allowTrailingUnknownBytes">Whether an unframed remainder is retained as an unknown region.</param>
      /// <param name="lengthCountsContentExactly">Whether the declared length counts the content exactly, instead of
      /// counting one byte more than the content as the length of an unnamed parent record does.</param>
      public static (int Offset, byte Tag, int DeclaredLength, ReadOnlyMemory<byte> LengthBytes, ReadOnlyMemory<byte> Payload, ReadOnlyMemory<byte> SubHeader, int ContentEnd, List<IRecord> Children) ReadParts(byte[] data, int offset, bool allowTrailingUnknownBytes = false, bool lengthCountsContentExactly = false)
      {
        if (!(offset + 2 <= data.Length))
          throw new InvalidDataException($"The parent TLV record at offset {offset:X} is truncated.");
        var tag = data[offset];
        if (!IsValidTLVTag(tag))
          throw new InvalidDataException($"The parent TLV record at offset {offset:X} has an invalid tag {tag:X2}.");

        var position = offset + 1;
        if (!TryReadVariableInteger(data, ref position, out var declaredLength))
          throw new InvalidDataException($"The parent TLV record at offset {offset:X} does not store a valid length.");

        // The content has to hold the sub-header length byte, at least one sub-header byte and one child record.
        if (declaredLength < 4)
          throw new InvalidDataException($"The parent TLV record at offset {offset:X} has an invalid declared length {declaredLength:X2}.");

        var payloadOffset = position;
        // An unnamed parent record declares one byte more than its content holds; a window description declares
        // the length of its content exactly.
        var payloadEndOffset = position + (int)declaredLength - (lengthCountsContentExactly ? 0 : 1);

        var payload = new ReadOnlyMemory<byte>(data, payloadOffset, payloadEndOffset - payloadOffset);

        var subheader = payload.Slice(0, 0).ToArray();
        var subHeaderLength = data[payloadOffset];

        if (!IsValidTLVTag(subHeaderLength))
        {
          if (subHeaderLength < 1 || subHeaderLength > declaredLength - 2)
            throw new InvalidDataException($"The parent TLV record at offset {offset:X} has an invalid sub-header length {subHeaderLength:X2}.");

          subheader = payload.Slice(0, subHeaderLength + 1).ToArray();
        }

        // Children are parsed within the proven parent boundary. Window descriptions may end in an opaque region,
        // which is retained below instead of being mistaken for a child record.
        List<IRecord> children = [];
        var startOfChildren = payloadOffset + subheader.Length;
        var behindBreaker = false;
        while (startOfChildren < payloadEndOffset)
        {
          // The run of child records is interrupted by the two byte breakers C0 FF, C1 FF and BF BF.
          // TODO: find out whether these breakers are markers or placeholders
          if (IsTwoByteBreaker(data, startOfChildren))
          {
            children.Add(new TwoByteBreakerRecord { Offset = startOfChildren, Payload = new ReadOnlyMemory<byte>(data, startOfChildren, 2) });
            startOfChildren += 2;
            behindBreaker = true;
            continue;
          }

          // Directly behind a breaker there can stand a run of bytes that is introduced by its own byte count,
          // e.g. 05 3C 03 00 00 11 for a five byte run. Such a run is only recognized behind a breaker, because its
          // byte count is indistinguishable from other content bytes everywhere else.
          if (behindBreaker && TryReadByteCountedRun(data, startOfChildren, payloadEndOffset, out var byteRun))
          {
            children.Add(byteRun);
            startOfChildren = byteRun.NextOffset;
            continue;
          }

          behindBreaker = false;

          if (TryReadTwoByteTLVRecord(data, startOfChildren, payloadEndOffset, out var twoByteRecord))
          {
            children.Add(twoByteRecord);
            startOfChildren = twoByteRecord.NextOffset;
            continue;
          }

          if (!IsValidTLVTag(data[startOfChildren]))
          {
            // Some descriptions hold a child with a tag outside the known range, although its length byte frames it
            // exactly. The bytes are kept as an unknown region and the run is resumed behind them, because the rest
            // of the description - in particular the dates - would otherwise be lost.
            if (!allowTrailingUnknownBytes)
              break;

            var resumption = FindResumptionOffset(data, startOfChildren + 2, payloadEndOffset);
            if (resumption < 0)
              break;

            children.Add(new UnknownRegionRecord { Offset = startOfChildren, Payload = new ReadOnlyMemory<byte>(data, startOfChildren, resumption - startOfChildren) });
            startOfChildren = resumption;
            continue;
          }

          // The observed compact date encoding starts with C0 rather than an ordinary length byte.
          if (allowTrailingUnknownBytes && TryReadRepeatedPrefixDates(data, startOfChildren, payloadEndOffset, out var compactDates))
          {
            children.Add(compactDates);
            startOfChildren = compactDates.NextOffset;
            continue;
          }

          // A child whose declared length reaches behind the buffer cannot be read as a record.
          var child = startOfChildren + 2 < data.Length && startOfChildren + 2 + data[startOfChildren + 1] <= data.Length
            ? CreateTLVRecord(data, startOfChildren, byte.MaxValue)
            : null;
          if (child is null || child.NextOffset > payloadEndOffset)
          {
            if (!allowTrailingUnknownBytes)
              throw new InvalidDataException($"The child TLV record at offset {startOfChildren:X} of the parent TLV record at offset {offset:X} reaches behind the parent record.");

            // Some descriptions hold a child whose length does not describe its own content. The bytes are kept as
            // an unknown region and the run is resumed behind them instead of giving up on the whole remainder.
            var resumption = FindResumptionOffset(data, startOfChildren + 2, payloadEndOffset);
            if (resumption < 0)
              break;

            children.Add(new UnknownRegionRecord { Offset = startOfChildren, Payload = new ReadOnlyMemory<byte>(data, startOfChildren, resumption - startOfChildren) });
            startOfChildren = resumption;
            continue;
          }

          children.Add(child);
          startOfChildren = child.NextOffset;
        }
        if (startOfChildren < payloadEndOffset)
        {
          var tail = new UnknownRegionRecord { Offset = startOfChildren, Payload = new ReadOnlyMemory<byte>(data, startOfChildren, payloadEndOffset - startOfChildren) };
          children.Add(tail);
        }

        return (offset, tag, (int)declaredLength, new ReadOnlyMemory<byte>(data, offset + 1, payloadOffset - offset - 1), payload, subheader, payloadEndOffset, children);
      }

      /// <summary>Finds the offset at which the run of child records can be resumed after an unusable child record.</summary>
      /// <param name="data">The complete project bytes.</param>
      /// <param name="from">The first offset to examine.</param>
      /// <param name="payloadEndOffset">The offset the parent record ends at.</param>
      /// <returns>The offset of a child record, or -1 if the remainder holds none.</returns>
      /// <remarks>
      /// Of all offsets that hold a well framed child record, the one is taken that yields the longest run of such
      /// records. Resuming at the first offset that only looks like a record would end the run again immediately.
      /// </remarks>
      static int FindResumptionOffset(byte[] data, int from, int payloadEndOffset)
      {
        int best = -1;
        int longestRun = 1;

        for (int p = from; p + 2 <= payloadEndOffset; ++p)
        {
          if (!IsValidTLVTag(data[p]) || p + 2 + data[p + 1] > payloadEndOffset)
            continue;

          int run = 0;
          for (int q = p; q + 2 <= payloadEndOffset && IsValidTLVTag(data[q]) && q + 2 + data[q + 1] <= payloadEndOffset; q += 2 + data[q + 1])
            ++run;

          if (run > longestRun)
          {
            longestRun = run;
            best = p;
          }
        }

        return best;
      }

      /// <summary>Frames the observed compact form of a window's creation and modification dates.</summary>
      /// <remarks>C0 repeats the following byte three times; 0D counts the thirteen literal bytes that follow.</remarks>
      static bool TryReadRepeatedPrefixDates(byte[] data, int offset, int payloadEndOffset, out RepeatedPrefixDatesRecord child)
      {
        child = null!;
        int end = Math.Min(payloadEndOffset, data.Length);
        int behind = offset + 17;
        if (behind > end || data[offset] != 0x86 || data[offset + 1] != 0xC0 || data[offset + 3] != 0x0D)
          return false;

        if (behind < end && !IsValidTLVTag(data[behind]) &&
            !(behind + 1 < end && data[behind] == 0xC0 && data[behind + 1] == 0xFF))
          return false;

        var candidate = new RepeatedPrefixDatesRecord { Offset = offset, Tag = 0x86, Payload = new ReadOnlyMemory<byte>(data, offset + 1, 16) };
        if (!HoldsPlausibleOriginDates(candidate.DecodeDates(), 0, 16))
          throw new InvalidDataException($"The compact dates record at offset {offset:X} holds an implausible date value.");

        child = candidate;
        return true;
      }

      /// <summary>Reads a parent record and its child records at the specified file offset.</summary>
      /// <param name="data">The complete project bytes.</param>
      /// <param name="offset">The byte offset of the parent record.</param>
      /// <returns>The parsed parent record.</returns>
      public static ParentRecord Read(byte[] data, int offset)
      {
        var (offs, tag, declaredLength, lengthBytes, payload, subheader, contentEnd, children) = ReadParts(data, offset);
        return new ParentRecord
        {
          Offset = offs,
          Tag = tag,
          DeclaredLength = declaredLength,
          LengthBytes = lengthBytes,
          Payload = payload,
          SubHeader = subheader,
          ContentEnd = contentEnd,
          Children = children
        };
      }
    }

    /// <summary>
    /// The description of a window: the named form of a parent record, whose payload is a name field, a run of child
    /// records and a trailing block.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In contrast to an unnamed parent record, the length of a window description counts its content exactly, so the
    /// description occupies one byte more than the length of a parent record announces. Its payload is the name field
    /// <c>&lt;field length&gt; 00 00 &lt;name&gt;</c>, then the child records, then the trailing block that begins where
    /// the child records end and that carries e.g. the marker of the long name of the window. The trailing block closes
    /// with the record <c>&lt;0x8B|0x9B&gt; 04 FF 7F 00 00</c>, and the long name and comment of the window stand in the
    /// block directly behind the description.
    /// </para>
    /// <para>
    /// Descriptions written by the old version 4.3380 hold no such closing record; their declared length counts one
    /// byte more than the content does, like the length of an unnamed parent record does. <see cref="Read"/> therefore
    /// frames the description by the closing record rather than by the version alone.
    /// </para>
    /// <para>
    /// The child records are nested: they are held by the <c>Children</c> property and are not entries of the record list,
    /// so that the list stays an exact partition of the body.
    /// </para>
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record WindowRecord() : ParentRecord
    {
      /// <summary>Gets the name decoded from the window description.</summary>
      public required string Name { get; init; }

      /// <summary>Gets a one-line view of the window name and child count for the debugger.</summary>
      private string DebuggerDisplay => $"WIN Offs={Offset:X}, Tag={Tag:X2}, L={DeclaredLength:X2}, Name={Name}, Children={Children.Count}";

      /// <summary>
      /// Dumps the record, its name field and, indented below it, its child records.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: WINDOW Tag={Tag:X2} Len={LengthDescription} Name=\"{Name}\" Children={Children.Count}");
        DumpSubHeader(writer);
        foreach (var child in Children)
          DumpNested(writer, child, NestedIndent);
      }

      /// <summary>The field in front of the child records of a window description holds the name of the window.</summary>
      protected override string SubHeaderHeading => "NameField";

      /// <summary>Reads a window description and its child records at the specified file offset.</summary>
      /// <param name="data">The complete project bytes.</param>
      /// <param name="offset">The byte offset of the window description.</param>
      /// <returns>The parsed window record.</returns>
      public new static WindowRecord Read(byte[] data, int offset)
      {
        // The description of a window closes with the record <8B|9B> 04 FF 7F 00 00 and declares the length of its
        // content exactly. A description that holds no such closing record (the ones written by version 4.3380)
        // declares one byte more than its content holds, like an unnamed parent record does.
        int lengthPosition = offset + 1;
        if (!TryReadVariableInteger(data, ref lengthPosition, out var declaredLength))
          throw new InvalidDataException($"The window record at offset {offset:X} does not store a valid length.");

        var parts = ReadParts(data, offset, allowTrailingUnknownBytes: true,
                              lengthCountsContentExactly: EndsAtClosingRecord(data, lengthPosition + (int)declaredLength));

        var nameField = parts.SubHeader;

        if (nameField.Length < 4 || nameField.Span[1] != 0x00 || nameField.Span[2] != 0x00)
          throw new InvalidDataException($"The window record at offset {offset:X} has an invalid name field.");

        int nameStart = 3;
        while (nameStart < nameField.Length && nameField.Span[nameStart] == 0)
          ++nameStart;

        // A NUL can separate the short name from opaque metadata within the same field.
        var nameBytes = nameField.Span[nameStart..];
        int terminator = nameBytes.IndexOf((byte)0);
        if (terminator >= 0)
          nameBytes = nameBytes[..terminator];
        if (nameBytes.IsEmpty)
          throw new InvalidDataException($"The window record at offset {offset:X} has an empty name field.");
        var name = LegacyShortNameEncoding.GetString(nameBytes);

        // The name can continue in a record of a two byte tag directly behind the name field: the window
        // GFGOh0233 is written as the name field GFGO followed by C1 30 05 68 30 32 33 33. The same record splits
        // the name of a dataset, see NameTailText.
        if (parts.Children.Count > 0 && NameTailText(parts.Children[0] as UnknownRegionRecord) is string nameTail)
          name += nameTail;

        return new WindowRecord
        {
          Offset = parts.Offset,
          Tag = parts.Tag,
          DeclaredLength = parts.DeclaredLength,
          LengthBytes = parts.LengthBytes,
          Payload = parts.Payload,
          SubHeader = parts.SubHeader,
          ContentEnd = parts.ContentEnd,
          Children = parts.Children,
          Name = name
        };
      }

      /// <summary>Checks whether a window description ends at the specified offset with its closing record.</summary>
      /// <param name="data">The complete project bytes.</param>
      /// <param name="end">The offset the description is assumed to end at.</param>
      /// <returns><see langword="true"/> when the six bytes in front of the offset are the closing record.</returns>
      static bool EndsAtClosingRecord(byte[] data, int end) =>
        end >= 6 && end <= data.Length &&
        data[end - 6] is 0x8B or 0x9B && data[end - 5] == 0x04 && data[end - 4] == 0xFF &&
        data[end - 3] == 0x7F && data[end - 2] == 0x00 && data[end - 1] == 0x00;
    }

    /// <summary>A record that carries the name of a sheet of a worksheet.</summary>
    public record SheetNameRecord : IRecord
    {
      /// <summary>Gets the length of the complete record in bytes.</summary>
      public required int Length { get; init; }

      /// <summary>Gets the name of the window that owns the sheet.</summary>
      public required string WindowName { get; init; }
      /// <summary>Gets the one-based sheet number.</summary>
      public required int SheetNumber { get; init; }

      /// <summary>Gets the number of columns announced for the sheet.</summary>
      public required int ColumnCount { get; init; }
      /// <summary>Gets the name of the sheet.</summary>
      public required string Name { get; init; }

      /// <summary>Gets a one-line view of the sheet name for the debugger.</summary>
      private string DebuggerDisplay => $"SHEETNAME Offs={Offset:X}, Window={WindowName}, Sheet={SheetNumber}, Columns={ColumnCount}, Name={Name}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: SHEETNAME Window={WindowName} Sheet={SheetNumber} Columns={ColumnCount} Name=\"{Name}\"");
      }
    }

    /// <summary>The compressed worksheet layout settings following a worksheet's <c>_LGS2</c> page parent.</summary>
    public sealed record WorksheetLayoutSettingsRecord : UnknownRegionRecord
    {
      /// <summary>Gets the advertised decompressed byte count.</summary>
      public required uint UncompressedLength { get; init; }

      /// <summary>Gets the raw LZ4 bytes, excluding the header and padding.</summary>
      public required ReadOnlyMemory<byte> CompressedData { get; init; }

      /// <inheritdoc/>
      public override string IntermediateDump =>
        $"WORKSHEETLAYOUTSETTINGS CompressedLength={CompressedData.Length:X} UncompressedLength={UncompressedLength:X} NextOffset={NextOffset:X8}";
    }

    /// <summary>A compressed graph settings block beginning with tag 81 and two variable-length byte counts.</summary>
    public sealed record GraphCompressedSettingsRecord : UnknownRegionRecord
    {
      /// <summary>Gets the advertised decompressed byte count.</summary>
      public required uint UncompressedLength { get; init; }

      /// <summary>Gets the raw LZ4 bytes, excluding the tag, counts and following padding.</summary>
      public required ReadOnlyMemory<byte> CompressedData { get; init; }

      /// <inheritdoc/>
      public override string IntermediateDump =>
        $"GRAPHCOMPRESSEDSETTINGS CompressedLength={CompressedData.Length:X} UncompressedLength={UncompressedLength:X} NextOffset={NextOffset:X8}";
    }

    /// <summary>The fixed worksheet page trailer preceding the separator and column designations.</summary>
    public sealed record PageTrailer : UnknownRegionRecord;

    /// <summary>
    /// Record that is defined by a preceding integer of variable length that designates the number of bytes of the following block, and
    /// a 0x0A after the block
    /// </summary>

    public record VariableLengthPrefixedRecord : UnknownRegionRecord
    {
      /// <summary>Gets the number of bytes occupied by the variable-length prefix.</summary>
      public int NumberOfLengthBytes { get; init; }

      /// <summary>Reads a length-prefixed record at the specified offset.</summary>
      /// <param name="data">The complete project bytes.</param>
      /// <param name="offset">The byte offset of the length prefix.</param>
      /// <returns>The parsed record and the offset immediately after it.</returns>
      public static (VariableLengthPrefixedRecord record, int nextOffset) Read(byte[] data, int offset) => Read(data, offset, data.Length);

      internal static (VariableLengthPrefixedRecord record, int nextOffset) Read(byte[] data, int offset, int end)
      {
        int position = offset;
        if (position >= end || !TryReadVariableInteger(data, ref position, out var length) || position > end)
          throw new InvalidDataException($"The variable run length record at offset {offset:X} has no valid byte count within its enclosing area.");
        int numberOfLengthBytes = position - offset;

        if (length > end - position)
          throw new InvalidDataException($"The variable run length record at offset {offset:X} reaches beyond its enclosing area.");

        // An empty block consists of its prefix alone; nonempty blocks require a closing line feed.
        if (length != 0)
        {
          position += (int)length;
          if (position == end || data[position++] != 0x0A)
            throw new InvalidDataException($"The variable run length record at offset {offset:X} is not closed by 0A.");
        }

        return (new VariableLengthPrefixedRecord { Offset = offset, Payload = data.AsMemory(offset, position - offset), NumberOfLengthBytes = numberOfLengthBytes }, position);
      }

      /// <summary>
      /// Gets the text that is represented by the bytes of the record, excluding the length prefix and the closing 0x0A.
      /// </summary>

      public string Text
      {
        get
        {
          if (Payload.Span.Length <= NumberOfLengthBytes)
            return string.Empty;

          var bytes = Payload.Span.Slice(NumberOfLengthBytes, Payload.Span.Length - NumberOfLengthBytes - 1);
          var idx = bytes.IndexOf((byte)0);

          if (idx >= 0)
            return Encoding.UTF8.GetString(bytes.Slice(0, idx));
          else
            return Encoding.UTF8.GetString(bytes);
        }
      }


      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: {this.GetType().Name} {BitConverter.ToString(Payload.Span[..Math.Min(16, Payload.Length)].ToArray()).Replace('-', ' ')}");

        if (Payload.Length > 16)
        {
          for (int i = 16; i < Payload.Length; i += 16)
          {
            var length = Math.Min(16, Payload.Length - i);
            writer.WriteLine($"          {Offset + i:X8}: {BitConverter.ToString(Payload.Span.Slice(i, length).ToArray()).Replace('-', ' ')}");
          }
        }
      }
    }


    /// <summary>
    /// An entry of a notes window in the note and folder section.
    /// </summary>
    /// <remarks>
    /// The payload of the record is the whole entry: the description, the name record, the text and the block that
    /// closes the entry, so that the record list stays an exact partition of the body.
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public sealed record NoteRecord : IRecord
    {
      /// <summary>Gets the tag byte that identifies the note entry.</summary>
      public required byte Tag { get; init; }

      /// <summary>Gets the name of the notes window.</summary>
      public required string Name { get; init; }

      /// <summary>Gets the text content of the notes window.</summary>
      public required string Text { get; init; }

      /// <summary>Gets a one-line view of the notes name for the debugger.</summary>
      private string DebuggerDisplay => $"NOTE Offs={Offset:X}, Tag={Tag:X2}, L={Payload.Length:X2}, Name={Name}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Payload.Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: NOTE Tag={Tag:X2} Length={Payload.Length:X2} Name=\"{Name}\" Text=\"{Text}\"");
      }
    }

    /// <summary>
    /// The entry of the project in the results log, the last entry of the note and folder section.
    /// </summary>
    /// <remarks>
    /// The payload of the record is the whole entry: the description, the name and the text.
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record ResultsLogRecord : IRecord
    {
      /// <summary>Gets the tag byte that identifies the results-log entry.</summary>
      public required byte Tag { get; init; }

      /// <summary>Gets the name of the results-log entry.</summary>
      public required string Name { get; init; }

      /// <summary>Gets the text content of the results-log entry.</summary>
      public required string Text { get; init; }

      /// <summary>Gets a one-line view of the entry name for the debugger.</summary>
      private string DebuggerDisplay => $"RESULTSLOG Offs={Offset:X}, Tag={Tag:X2}, L={Payload.Length:X2}, Name={Name}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Payload.Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: RESULTSLOG Tag={Tag:X2} Length={Payload.Length:X2} Name=\"{Name}\" Text=\"{Text}\"");
      }
    }

    /// <summary>
    /// The bytes that start window section (00 00 00 00 00 0A 00)
    /// </summary>
    public record WindowSectionHeaderRecord : UnknownRegionRecord;

    /// <summary>
    /// The bytes that close the window section (00 00 00 00 00 0A 00)
    /// </summary>
    public record WindowSectionTerminatorRecord : UnknownRegionRecord;


    /// <summary>
    /// The bytes that start the note and folder section (00 0A 00 00 00 00 0A 00)
    /// </summary>
    public record NoteSectionHeaderRecord : UnknownRegionRecord;

    /// <summary>
    /// The bytes that close the note and folder section (00 00 00 00 00 00 0A 00)
    /// </summary>
    public record NoteSectionTerminatorRecord : UnknownRegionRecord;

    /// <summary>
    /// The project tree: the block that names the folders of the project and the books, matrices, graphs and notes
    /// they hold, and therefore the place where the sheet names of the project are declared.
    /// </summary>
    /// <remarks>
    /// The record starts at the byte count of the block. Like the length byte of a <see cref="ParentRecord"/>, that
    /// byte count counts one byte more than the run behind it, so the block ends at <c>Offset + 1 + DeclaredLength</c>.
    /// The entries of the block are not read yet, so its bytes are kept as the payload of the record.
    /// </remarks>
    [System.Diagnostics.DebuggerDisplay("{DebuggerDisplay,nq}")]
    public record ProjectTreeRecord : IRecord
    {
      /// <summary>Gets the length of the complete tree block in bytes.</summary>
      public required int Length { get; init; }

      /// <summary>Gets the length value declared in the tree block.</summary>
      public required int DeclaredLength { get; init; }

      /// <summary>Gets a one-line view of the announced length for the debugger.</summary>
      private string DebuggerDisplay => $"TREE Offs={Offset:X}, L={Length:X}, Declared={DeclaredLength:X}";

      /// <inheritdoc/>
      public override int NextOffset => Offset + Length;

      /// <summary>
      /// Dumps the content to the specified writer.
      /// </summary>
      /// <param name="writer">The writer.</param>
      public override void Dump(TextWriter writer)
      {
        writer.WriteLine($"{Offset:X8}: PROJECTTREE DeclaredLength={DeclaredLength:X} Content={Offset + 5:X8}..{NextOffset:X8}");
      }
    }

    /// <summary>The indent the lines of a record nested inside another record get.</summary>
    /// <remarks>The indent is the width of the offset prefix of a dump line, so that the offsets of nested records
    /// and of the continuation lines of a long payload stay aligned.</remarks>
    const string NestedIndent = "          ";

    /// <summary>Dumps a record nested inside another record, shifting every line of its output by the given indent.</summary>
    static void DumpNested(TextWriter writer, IRecord record, string indent)
    {
      var nested = new StringWriter();
      record.Dump(nested);
      foreach (var line in nested.ToString().Split('\n'))
      {
        var text = line.TrimEnd('\r');
        if (text.Length > 0)
          writer.WriteLine(indent + text);
      }
    }

    /// <summary>Formats bytes as the space separated hexadecimal pairs the record dumps use.</summary>
    /// <param name="bytes">The bytes to format.</param>
    static string ToHex(ReadOnlySpan<byte> bytes) => BitConverter.ToString(bytes.ToArray()).Replace('-', ' ');

  }
}
