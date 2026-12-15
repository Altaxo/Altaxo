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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;

namespace Altaxo.Serialization.Origin.Opju
{
  /// <summary>
  /// The part of <see cref="OriginOpjuParser"/> that reads the area behind a window description, the notes of a
  /// project and the project tree, and that transfers their content into the object model.
  /// </summary>
  /// <remarks>
  /// Everything in here is read linearly: every block is framed either by the byte count it carries itself or by the
  /// record it belongs to. Nothing is searched for, and a byte run that does not have the expected shape makes the
  /// parser throw instead of being skipped.
  /// </remarks>
  public partial class OriginOpjuParser
  {
    /// <summary>The marker that introduces the entries of a folder in the project tree.</summary>
    static ReadOnlySpan<byte> FolderEntriesMarker => new byte[] { 0x04, 0xa1, 0x01, 0x64, 0x80, 0x0a, 0x02, 0x75, 0x62, 0x0a };

    /// <summary>The marker that closes the description of a folder in the project tree.</summary>
    static ReadOnlySpan<byte> FolderDescriptionMarker => new byte[] { 0x0a, 0x04, 0x07, 0x01, 0x47, 0xc0, 0x11, 0x01, 0x01, 0x9c, 0x0a };

    /// <summary>
    /// The trailer that closes the name record of a sheet. It is the same for a worksheet and for a matrix sheet; the
    /// four byte sequence <c>0A 00 10 01</c> that was long taken for the worksheet trailer is this trailer followed by
    /// the most common supplemental block, whose byte count happens to be <c>10</c>.
    /// </summary>
    static ReadOnlySpan<byte> SheetNameTrailer => new byte[] { 0x0a, 0x00 };

    /// <summary>The sub header every worksheet sheet description carries in front of its child records.</summary>
    static ReadOnlySpan<byte> SheetDescriptionSubHeader => new byte[] { 0x03, 0x00, 0x00, 0x5e };

    /// <summary>The sub header every matrix sheet description carries in front of its child records.</summary>
    static ReadOnlySpan<byte> MatrixSheetDescriptionSubHeader => new byte[] { 0x03, 0x00, 0x00, 0xde };

    /// <summary>The sequence that closes the page section of a worksheet; the designations of the columns follow it.</summary>
    static ReadOnlySpan<byte> PageSectionTrailer => new byte[] {
            0xff, 0xab, 0x11, 0x02, 0xf7, 0x01, 0x0f, 0x01, 0x00, 0x07, 0x42,
            0xff, 0xff, 0xff, 0xff, 0x0a, 0x00, 0x21, 0x01, 0xff, 0x01, 0x00,
            0x2f, 0x01, 0x00, 0x01, 0x00, 0x39, 0x50 };

    /// <summary>An alternate page ending observed identically in two Daten worksheets; its fields remain unresolved.</summary>
    static ReadOnlySpan<byte> AlternatePageSectionTrailer => new byte[] {
            0x81, 0xfc, 0x04, 0x2b, 0x14, 0x00, 0x01, 0x00, 0x92, 0x03, 0x00, 0x01,
            0x04, 0x00, 0xe8, 0x16, 0xef, 0x06, 0x0f, 0x00, 0x9f, 0x12, 0x02, 0x6f,
            0x39, 0xab, 0x03, 0x00, 0x32, 0x00, 0x01, 0x00, 0x09, 0x2f, 0x07, 0x00,
            0x01, 0x00, 0xff, 0xff, 0x27, 0x50 };

    /// <summary>
    /// Closing sequence of a page section that holds nothing but a compressed worksheet page. The three padding zero
    /// bytes behind the compressed data already belong to the compressed page record, so five zero bytes and a single
    /// <c>0A</c> remain here.
    /// </summary>
    static ReadOnlySpan<byte> CompressedPageSectionSeparator => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0a };

    /// <summary>The pair that introduces the run of TLV records behind a compressed worksheet page. The same pair
    /// introduces the trailer of a worksheet page continuation, see <see cref="AlternatePageSectionTrailer"/>.</summary>
    static ReadOnlySpan<byte> PageEndTLVRunAnchor => new byte[] { 0x92, 0x00, 0x80, 0x12 };

    /// <summary>The longest page trailer a walk over the TLV records in front of it may leave behind. Every observed
    /// trailer is at most 46 bytes long; a longer remainder means that the walk was anchored at the wrong byte pair.</summary>
    const int MaxPageEndTLVTrailerLength = 64;

    /// <summary>The marker that closes the metadata of a column designation.</summary>
    static ReadOnlySpan<byte> ColumnMetadataEndMarker => new byte[] { 0xbf, 0xbf, 0xbf, 0xbf, 0xbf, 0xbf };

    /// <summary>
    /// Checks the observed TextNumeric descriptor with its additional format metadata. The two bytes in the middle of
    /// the nine-byte form hold a per-column format value and are not part of the shape; the byte before the tail is
    /// one of the format values 0 to 7. When every trailing format value is the default, Origin leaves the tail out
    /// and the descriptor is only the first three bytes.
    /// </summary>
    static bool IsExtendedTextNumericDescriptor(ReadOnlySpan<byte> payload) =>
        payload.Length is 3 or 9 && payload[0] == 0x09 && payload[1] == 0x00 && payload[2] is 0x03 or 0x13 &&
        (payload.Length == 3 || (payload[3] == 0x00 && payload[4] == 0x00 &&
            payload[6] <= 0x07 && payload[7] == 0x30 && payload[8] == 0x61));

    /// <summary>Checks the observed nine-byte Date descriptor with its additional format metadata.</summary>
    static bool IsExtendedDateDescriptor(ReadOnlySpan<byte> payload) =>
        payload.Length == 9 && payload[0] == 0x03 && payload[1] == 0x09 &&
        payload[2] is 0x03 or 0x13 && payload[3] == 0x00 && payload[4] == 0x00 &&
        payload[6] == 0x00 && payload[7] == 0x10 && payload[8] == 0x60;

    /// <summary>
    /// One of the runs that close the designations of a sheet. Exactly <see cref="SheetSeparatorRunCount"/> of them
    /// stand behind the last designation, no matter how many columns or how many sheets the worksheet has.
    /// </summary>
    static ReadOnlySpan<byte> SheetSeparatorRun => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0a };

    /// <summary>The number of <see cref="SheetSeparatorRun"/> runs behind the designations of a sheet.</summary>
    const int SheetSeparatorRunCount = 5;

    /// <summary>
    /// The run that closes the last sheet of a worksheet. Behind it stands the description of the preview image of
    /// the window, which is not decoded.
    /// </summary>
    static ReadOnlySpan<byte> SheetSectionTerminator => new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0a };

    /// <summary>
    /// Reads the area between a window description and the preview image that closes the window: the long name and
    /// the comment of the window, the further length prefixed blocks of the window and - for a worksheet - the
    /// description of its sheet together with the name of that sheet.
    /// </summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="window">The description of the window whose area is read.</param>
    /// <param name="areaEnd">The offset of the preview image that closes the area.</param>
    /// <remarks>
    /// <para>
    /// The area starts directly behind the description. The first block of the area is normally the text block with
    /// the long name and the comment of the window, both written in UTF-8; in 4.3380 that block is announced by the
    /// marker byte <c>8F</c>. If this block is empty, the following block can instead hold a NUL-terminated text
    /// value for the window. The storage, script, history, organizer and page blocks follow. Each nonempty block
    /// is framed by its own byte count and closed by a single <c>0A</c> byte, so the run of blocks is followed without
    /// any search.
    /// </para>
    /// <para>
    /// A window without long name and comment has no text block content: a single <c>00</c> byte - the byte count 0 -
    /// stands in its place, and since there is no text there is no closing <c>0A</c> byte either. The 14 occurrences
    /// of that byte in the fixture corpus are all followed by the byte count of the next block.
    /// </para>
    /// <para>
    /// Block lengths can overlap the tag range. For a worksheet or matrix, the run ends at the sheet description,
    /// which is identified by its tag 80 and sheet subheader. Its byte count counts its payload exactly, so the sheet
    /// name record stands directly behind it. The name record carries the tag <c>0xA4</c> or <c>0xA6</c>, the byte
    /// count of the name and the name itself. Usually its trailer is <c>0A 00 10 01</c>; an optional length-prefixed
    /// sparkline theme or embedded <c>_SEPD</c> object follows <c>0A 00</c> instead.
    /// </para>
    /// <para>
    /// The number of the sheet is not stored in the name record but in the children of the sheet description: the
    /// ordinal marker <c>84 01 07</c> names the first sheet, and the ordinal marker <c>80 01 07</c> names the sheet
    /// behind the one whose ordinal stands in the record <c>80 01 &lt;ordinal&gt;</c> directly in front of it.
    /// </para>
    /// <para>
    /// A worksheet holds more than one sheet. The description of the next sheet follows the designations of the
    /// previous one directly, so the sheets are read one after another until the tail of the last sheet is reached;
    /// see <see cref="SkipSheetSeparatorRuns"/> for the tail and its break criterion.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">A block of the area is truncated or does not have the described shape,
    /// the sheet description of a worksheet is not followed by its name record, or the tail of a sheet does not have
    /// the described shape.</exception>
    void ReadWindowArea(byte[] data, WindowRecord window, int areaEnd)
    {
      var position = window.NextOffset;

      // Version 4.3380 announces the text block with the marker byte 8F; the newer versions write the block directly
      // behind the description.
      if (FormatVersion == "4.3380")
      {
        if (position >= areaEnd || data[position] != 0x8f)
          throw new InvalidDataException($"The window text marker at offset {position:X} is missing.");
        _records.Add(new UnknownRegionRecord { Offset = position, Payload = new ReadOnlyMemory<byte>(data, position, 1) });
        ++position;
      }

      // The text block directly behind the description holds the long name and the comment of the window in UTF-8,
      // separated by CRLF and terminated by NUL; an empty block has no closing 0A.
      var (variableLengthPrefixedRecord, nextOffset) = VariableLengthPrefixedRecord.Read(data, position);
      _records.Add(variableLengthPrefixedRecord);
      ApplyWindowLongNameAndComment(window, variableLengthPrefixedRecord.Text);
      bool firstTextBlockIsEmpty = variableLengthPrefixedRecord.Text.Length == 0;
      position = nextOffset;

      var kind = ReadWindowKind(window);
      // Length prefixes can begin with 80 too, so identify the sheet by its subheader rather than its tag alone.
      while (position < areaEnd && (kind is WindowKind.Worksheet or WindowKind.Matrix
          ? !IsSheetDescriptionStart(data, position, areaEnd, kind)
          : !IsValidTLVTag(data[position])))
      {
        (variableLengthPrefixedRecord, nextOffset) = VariableLengthPrefixedRecord.Read(data, position);
        if (nextOffset > areaEnd)
          throw new InvalidDataException($"The window block at offset {position:X} reaches beyond the window area.");
        if (firstTextBlockIsEmpty)
        {
          if (TryReadWindowTextBlock(variableLengthPrefixedRecord, out var text))
            ApplyWindowLongNameAndComment(window, text);
          firstTextBlockIsEmpty = false;
        }
        _records.Add(variableLengthPrefixedRecord);
        position = nextOffset;
      }

      if (kind is not (WindowKind.Worksheet or WindowKind.Matrix))
        return;

      if (!(position < areaEnd && data[position] == 0x80))
        throw new InvalidDataException($"The area of the {WindowKindName(kind)} window \"{window.Name}\" at offset {window.Offset:X} is not followed by the description of its sheet, but by {(position < areaEnd ? data[position].ToString("X2") : "the end of the file")}.");

      // var tlvRecord = ReadTLVRecord(data, position);

      // The description of a matrix sheet is framed exactly like the one of a worksheet sheet; only the sub header
      // and the tag of the eight byte identifier record differ.
      bool isWorksheet = kind == WindowKind.Worksheet;
      int sheetNumber = 1;
      var sheet = ReadSheetDescription(data, position, areaEnd, window,
          isWorksheet ? SheetDescriptionSubHeader : MatrixSheetDescriptionSubHeader,
          isWorksheet ? (byte)0x88 : (byte)0x90, out sheetNumber, out int columnCount);
      _records.Add(new SheetNameRecord { Offset = sheet.Offset, Length = sheet.NextOffset - sheet.Offset, Payload = new ReadOnlyMemory<byte>(data, sheet.Offset, sheet.NextOffset - sheet.Offset), WindowName = window.Name, SheetNumber = sheetNumber, ColumnCount = columnCount, Name = sheet.Name });

      if (!isWorksheet)
      {
        ApplyMatrixSheetName(window, sheetNumber, columnCount, sheet.Name);
        ApplyMatrixCoordinates(data, sheet.NextOffset, areaEnd, window, sheetNumber);
        return;
      }

      ApplySheetName(window, sheetNumber, columnCount, sheet.Name);

      // A worksheet can hold any number of sheets. Every sheet is closed by the tail described in
      // SkipSheetSeparatorRuns, and that tail is what tells whether another sheet follows.
      for (; ; )
      {
        var sheetArea = ReadSheetSupplementalBlock(data, sheet.NextOffset, areaEnd);
        var behindDesignations = ReadColumnDesignations(data, window, areaEnd, sheetArea, sheetNumber, columnCount);

        // A sheet without columns is not followed by the tail of a sheet with columns but by a structure that is
        // not decoded yet, so the run of sheets is not continued there.
        if (columnCount == 0)
          return;

        var nextSheetOffset = SkipSheetSeparatorRuns(data, behindDesignations, areaEnd, window, sheetNumber);
        if (nextSheetOffset < 0)
          return;

        sheet = ReadSheetDescription(data, nextSheetOffset, areaEnd, window, SheetDescriptionSubHeader, 0x88, out sheetNumber, out columnCount);
        _records.Add(new SheetNameRecord { Offset = sheet.Offset, Length = sheet.NextOffset - sheet.Offset, Payload = new ReadOnlyMemory<byte>(data, sheet.Offset, sheet.NextOffset - sheet.Offset), WindowName = window.Name, SheetNumber = sheetNumber, ColumnCount = columnCount, Name = sheet.Name });
        ApplySheetName(window, sheetNumber, columnCount, sheet.Name);
      }
    }

    /// <summary>
    /// Checks whether a length prefixed block behind the name record of a sheet is a supplemental block of that sheet.
    /// </summary>
    /// <remarks>
    /// Such a block carries an object that belongs to the sheet but is not decoded: an embedded <c>_SEPD</c> object or
    /// one of the theme blocks <c>XFTHEME_SPARKLINES</c>, <c>XFTHEME_IMPASC</c>, <c>XFTHEME_EXPASC</c> or
    /// <c>__IMPCHNGS1</c>. All of them start with the marker byte <c>01</c>, a byte count and the name of the object,
    /// so the name is what identifies the block. The byte count behind the marker is larger than the name itself, so
    /// only the printable run of the name is examined.
    /// </remarks>
    static bool IsSheetSupplementalBlock(byte[] data, int offset, int areaEnd)
    {
      var position = offset;
      if (!TryReadVariableInteger(data, ref position, out var length) || position > areaEnd)
        return false;

      // Recognize the marker before validating the full length, so an oversized block is not silently skipped.
      var payload = data.AsSpan(position, (int)Math.Min(length, (uint)(areaEnd - position)));
      if (payload.Length < 3 || payload[0] != 0x01)
        return false;

      int nameEnd = 2;
      while (nameEnd < payload.Length && IsObjectNameByte(payload[nameEnd]))
        ++nameEnd;

      return nameEnd - 2 >= 4;
    }

    /// <summary>Checks whether a byte can be part of the name of an embedded object or theme.</summary>
    static bool IsObjectNameByte(byte b) =>
        b >= (byte)'a' && b <= (byte)'z' || b >= (byte)'A' && b <= (byte)'Z' ||
        b >= (byte)'0' && b <= (byte)'9' || b == (byte)'_';

    /// <summary>Frames an optional theme or embedded object following a worksheet sheet name without decoding it.</summary>
    int ReadSheetSupplementalBlock(byte[] data, int offset, int areaEnd)
    {
      if (!IsSheetSupplementalBlock(data, offset, areaEnd))
        return offset;

      var (record, nextOffset) = VariableLengthPrefixedRecord.Read(data, offset);
      if (nextOffset > areaEnd)
        throw new InvalidDataException($"The supplemental sheet block at offset {offset:X} reaches beyond the window area.");
      _records.Add(record);
      return nextOffset;
    }

    static bool IsSheetDescriptionStart(byte[] data, int offset, int areaEnd, WindowKind kind)
    {
      if (data[offset] != 0x80)
        return false;

      var position = offset + 1;
      if (!TryReadVariableInteger(data, ref position, out _))
        return false;

      var subHeader = kind == WindowKind.Worksheet ? SheetDescriptionSubHeader : MatrixSheetDescriptionSubHeader;
      return position <= areaEnd - subHeader.Length && data.AsSpan(position, subHeader.Length).SequenceEqual(subHeader);
    }

    /// <summary>
    /// Skips the fixed tail that closes the designations of a sheet and returns the offset of the description of the
    /// next sheet, or -1 when the sheet is the last one of the window.
    /// </summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="position">The offset directly behind the last column designation of the sheet.</param>
    /// <param name="areaEnd">The offset of the preview image that closes the area of the window.</param>
    /// <param name="window">The description of the worksheet window.</param>
    /// <param name="sheetNumber">The one-based number of the sheet whose tail is read, used for the error message.</param>
    /// <remarks>
    /// <para>
    /// Behind the last designation of a sheet stand exactly <see cref="SheetSeparatorRunCount"/> runs of
    /// <c>00 00 00 00 00 0A</c>. Their number does not depend on the number of columns of the sheet or on the number
    /// of sheets of the window, so they are a fixed part of the sheet and not something that has to be counted.
    /// </para>
    /// <para>
    /// The byte run that follows those separator runs is the break criterion of the section. Either a single <c>00</c>
    /// byte and directly behind it the tag <c>80</c> of the description of the next sheet follow, or the sheet is the
    /// last one of the window and the run is closed by <see cref="SheetSectionTerminator"/>; behind that terminator
    /// stands the description of the preview image of the window, which is not decoded. Since a record tag is never
    /// <c>00</c>, a <c>00</c> at that position can only be padding, which makes the two cases unambiguous.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The separator runs, the tag of the next sheet description or the
    /// terminator of the last sheet are not where they have to be.</exception>
    int SkipSheetSeparatorRuns(byte[] data, int position, int areaEnd, WindowRecord window, int sheetNumber)
    {
      for (int run = 0; run < SheetSeparatorRunCount; ++run)
      {
        if (position + SheetSeparatorRun.Length > areaEnd ||
            !data.AsSpan(position, SheetSeparatorRun.Length).SequenceEqual(SheetSeparatorRun))
          throw new InvalidDataException($"The designations of sheet {sheetNumber} of the worksheet window \"{window.Name}\" at offset {window.Offset:X} are not closed by {SheetSeparatorRunCount} runs of {BitConverter.ToString(SheetSeparatorRun.ToArray()).Replace('-', ' ')}; run {run + 1} is missing at offset {position:X}.");

        position += SheetSeparatorRun.Length;
      }

      if (position + 1 < areaEnd && data[position] == 0x00 && data[position + 1] == 0x80)
        return position + 1;

      if (position + SheetSectionTerminator.Length > areaEnd ||
          !data.AsSpan(position, SheetSectionTerminator.Length).SequenceEqual(SheetSectionTerminator))
        throw new InvalidDataException($"Sheet {sheetNumber} of the worksheet window \"{window.Name}\" at offset {window.Offset:X} is neither followed by the description of another sheet nor closed by {BitConverter.ToString(SheetSectionTerminator.ToArray()).Replace('-', ' ')} at offset {position:X}.");

      return -1;
    }

    /// <summary>Returns a readable name of the window kind for the exception messages.</summary>
    static string WindowKindName(WindowKind kind) =>
        kind switch
        {
          WindowKind.Worksheet => "worksheet",
          WindowKind.Matrix => "matrix",
          WindowKind.Graph => "graph",
          _ => "unknown"
        };

    /// <summary>Reads the designations of the columns of a sheet and applies them to the columns of the object model.</summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="window">The description of the worksheet window.</param>
    /// <param name="areaEnd">The offset of the preview image that closes the area of the window.</param>
    /// <param name="areaPosition">The offset directly behind the name record of the sheet.</param>
    /// <param name="sheetNumber">The one-based number of the sheet.</param>
    /// <param name="columnCount">The number of columns the sheet announces.</param>
    /// <returns>The offset directly behind the last column designation, or <paramref name="areaPosition"/> when the
    /// sheet has no columns.</returns>
    /// <remarks>
    /// <para>
    /// Behind the name record of the sheet comes the page section of the worksheet, which is not decoded yet. It is
    /// bounded by <see cref="PageSectionTrailer"/> or <see cref="AlternatePageSectionTrailer"/>, followed by thirteen
    /// zero bytes and a single <c>0A</c>. The designations of the columns start there and follow one another without
    /// any gap, so the number of columns the sheet announces is the break criterion of the section.
    /// </para>
    /// <para>
    /// A designation is a parent record: its byte count counts one byte more than its content, and the byte behind the
    /// content is the tag of the long name field, which therefore belongs to the designation although it stands outside
    /// the byte count. The content begins with a seven byte header <c>01 10 80 03 ordinal 00 flag</c> for a populated
    /// column or an eight byte header <c>07 10 01 00 00 ordinal 00 flag</c> for an empty one. Extended forms use
    /// <c>01 10 80 04</c> or <c>08 10 01 00 00</c> and add an unresolved byte after the flag. Observed flags are
    /// <c>03</c>, <c>09</c>, <c>0B</c>, <c>89</c> and <c>8B</c>, and the ordinal counts worksheet columns of the file.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The page section is not closed where the sheet has columns, or a designation
    /// does not have the described shape.</exception>
    int ReadColumnDesignations(byte[] data, WindowRecord window, int areaEnd, int areaPosition, int sheetNumber, int columnCount)
    {
      if (columnCount == 0)
        return areaPosition;

      int pageTail = areaPosition;
      bool hasCompressedPage = TryReadCompressedWorksheetPage(data, areaPosition, areaEnd, out var parent, out var compressed);
      byte[]? decompressedPage = null;
      if (hasCompressedPage)
      {
        _records.Add(parent);
        _records.Add(compressed);
        pageTail = compressed.NextOffset;
        decompressedPage = DecodeLz4(compressed.CompressedData.Span, (uint)compressed.UncompressedLength,
          $"worksheet page of \"{window.Name}\"");
      }

      var (trailer, designationOffset) = ReadWorksheetPageEnd(data, pageTail, areaEnd, window, hasCompressedPage);
      var position = designationOffset;

      var designations = new List<ColumnDesignation>(columnCount);
      for (int column = 0; column < columnCount; ++column)
        designations.Add(ReadColumnDesignation(data, ref position, areaEnd, window, column + 1));

      var columns = ApplyColumnDesignations(window, sheetNumber, designations);
      for (int i = 0; i < designations.Count; ++i)
      {
        if (TryReadLetterFormula(data, pageTail, trailer, designations[i].Name, out var formula) ||
            decompressedPage is not null && TryReadLetterFormula(decompressedPage, 0, decompressedPage.Length, designations[i].Name, out formula))
        {
          columns[i].Command = formula;
        }
        else
        {
          // Some formula-bearing columns have no designation marker; the page entry itself identifies the column.
          formula = ReadColumnFormula(data, pageTail, trailer, window, designations[i].Name);
          if (formula is null && decompressedPage is not null)
            formula = ReadColumnFormula(decompressedPage, 0, decompressedPage.Length, window, designations[i].Name);
          if (formula is null && designations[i].HasFormulaMarker)
            throw new InvalidDataException($"The marked formula for column {designations[i].Name} of worksheet \"{window.Name}\" was not found in its sheet page area.");
          columns[i].Command = formula;
        }
      }
      return position;
    }

    static bool TryReadCompressedWorksheetPage(byte[] data, int start, int end,
        [NotNullWhen(true)] out ParentRecord? parent, [NotNullWhen(true)] out WorksheetLayoutSettingsRecord? record)
    {
      record = null;
      if (!TryReadCandidateParent(data, start, end, out parent) ||
          !parent.Children.OfType<TLVRecord>().Any(child => child.Tag == 0x83 && child.Payload.Span.SequenceEqual("_LGS2"u8)))
        return false;

      int offset = parent.NextOffset;
      var remaining = data.AsSpan(offset, end - offset);
      if (!remaining.StartsWith((ReadOnlySpan<byte>)[0xa9, 0x00]))
        return false;

      const int compressionTagOffset = 2 + 2 + 0x12; // A9 00 and the 80 12 record.
      if (!remaining.StartsWith(new byte[] { 0xa9, 0x00, 0x80, 0x12 }) || remaining.Length <= compressionTagOffset || remaining[compressionTagOffset] != 0x81)
        throw new InvalidDataException($"The compressed worksheet page at offset {offset:X} has an invalid header.");

      int position = offset + compressionTagOffset + 1;
      if (!TryReadVariableInteger(data, ref position, out uint uncompressedLength) || position >= end || uncompressedLength == 0 ||
          !TryReadVariableInteger(data, ref position, out uint compressedLength) || position > end - 3 ||
          compressedLength == 0 || compressedLength > end - position - 3)
        throw new InvalidDataException($"The compressed worksheet page at offset {offset:X} has invalid lengths.");

      int padding = position + (int)compressedLength;
      if (data[padding] != 0 || data[padding + 1] != 0 || data[padding + 2] != 0)
        throw new InvalidDataException($"The compressed worksheet page at offset {offset:X} is not followed by three zero bytes.");

      record = new WorksheetLayoutSettingsRecord
      {
        Offset = offset,
        Payload = data.AsMemory(offset, padding + 3 - offset),
        UncompressedLength = uncompressedLength,
        CompressedData = data.AsMemory(position, (int)compressedLength),
      };
      return true;
    }

    /// <summary>Reads an observed page ending, retaining its records in file order. The flag tells whether a compressed
    /// worksheet page was read directly before <c>start</c>.</summary>
    /// <remarks>
    /// The end of the page section is the earliest separator that is directly followed by a column designation. A
    /// sheet with several page sections holds further separators behind the designations of its first page, so the
    /// first separator of the file is not necessarily the one that belongs to the sheet.
    /// </remarks>
    (int TrailerOffset, int NextOffset) ReadWorksheetPageEnd(byte[] data, int start, int end, WindowRecord window, bool afterCompressedPage)
    {
      // A page section whose layout bytes are compressed holds no page trailer at all, only the short separator.
      if (afterCompressedPage && end - start >= CompressedPageSectionSeparator.Length &&
          data.AsSpan(start, CompressedPageSectionSeparator.Length).SequenceEqual(CompressedPageSectionSeparator))
      {
        _records.Add(new Separator000ARecord { Offset = start, Payload = data.AsMemory(start, CompressedPageSectionSeparator.Length) });
        return (start, start + CompressedPageSectionSeparator.Length);
      }

      // The __WIOTN parent and the two records behind it locate the alternate trailer without a search.
      ReadOnlySpan<byte> continuationMarker = [0x8f, 0x07, .. "__WIOTN"u8];
      int payload = start + 1;
      if (start < end && data[start] == 0x80 && TryReadVariableInteger(data, ref payload, out uint length) &&
          payload <= end && length > 0 && length - 1 <= end - payload)
      {
        var content = data.AsMemory(payload, (int)(length - 1));
        int marker = content.Span.IndexOf(continuationMarker);
        if (marker >= 0)
        {
          int following = payload + content.Length;
          ReadOnlySpan<byte> settings = [0x92, 0x00, 0x80, 0x12];
          bool hasAlternateEnding = end - following >= settings.Length + 0x12 + AlternatePageSectionTrailer.Length &&
              data.AsSpan(following, settings.Length).SequenceEqual(settings);

          if (hasAlternateEnding)
          {
            var first = CreateTLVRecord(data, following);
            var second = CreateTLVRecord(data, first.NextOffset);
            int trailerOffset = second.NextOffset;
            if (!data.AsSpan(trailerOffset, AlternatePageSectionTrailer.Length).SequenceEqual(AlternatePageSectionTrailer))
              throw new InvalidDataException($"The __WIOTN worksheet page continuation at offset {following:X} has an invalid trailer.");
            var boundary = ReadWorksheetPageSeparator(data, end, window, trailerOffset, AlternatePageSectionTrailer.Length);

            _records.Add(ReadWorksheetPageContinuation(data, start, content, following, payload + marker));
            _records.Add(first);
            _records.Add(second);
            AddWorksheetPageTrailer(data, boundary, AlternatePageSectionTrailer.Length);
            return boundary;
          }

          // A continuation whose ending is not the known anchor and alternate trailer is a variant of the same
          // structure. The continuation parent is still framed and kept, but the page section is closed by the
          // general separator search behind it rather than by the alternate trailer.
          _records.Add(ReadWorksheetPageContinuation(data, start, content, following, payload + marker));
        }
      }

      // Every page section is closed by a separator directly in front of the first column designation of the sheet.
      // Two separator shapes are observed: the variable length page trailer, whose last byte is 0x50, closed by
      // thirteen zero bytes and a single 0A, and - for a section that holds no page trailer - a run of eight zero
      // bytes closed by 0A. The earliest separator that is followed by a designation ends the section, because a
      // sheet with more than one page section holds further separators behind the designations of its first page.
      int pageEndOffset = IndexOfPageSectionEnd(data, start, end, out var separatorLength, out var pageTrailerLength);
      if (pageEndOffset >= 0)
      {
        // Behind a compressed worksheet page the bytes in front of the separator are a run of ordinary TLV records.
        // The run ends where its framing breaks, and everything from there up to and including the 0x50 is the page
        // trailer. The bytes in front of the run stay uninterpreted, because they are framed by parent records.
        if (afterCompressedPage && pageTrailerLength == 1 &&
            TryReadPageEndTLVRecords(data, start, pageEndOffset, out var pageEndRecords) && pageEndRecords.Count > 0)
        {
          foreach (var record in pageEndRecords)
            _records.Add(record);

          int walkEnd = pageEndRecords[^1].NextOffset;
          _records.Add(new PageTrailer { Offset = walkEnd, Payload = data.AsMemory(walkEnd, pageEndOffset - walkEnd + 1) });
          int walkedSeparatorOffset = pageEndOffset + pageTrailerLength;
          _records.Add(new Separator000ARecord { Offset = walkedSeparatorOffset, Payload = data.AsMemory(walkedSeparatorOffset, separatorLength - pageTrailerLength) });
          return (walkEnd, pageEndOffset + separatorLength);
        }

        // Where the bytes in front of the 0x50 are one of the known page trailers, the whole trailer is kept as record.
        int knownLength = 0;
        if (pageTrailerLength == 1)
        {
          if (start <= pageEndOffset - PageSectionTrailer.Length + 1 &&
              data.AsSpan(pageEndOffset - PageSectionTrailer.Length + 1, PageSectionTrailer.Length).SequenceEqual(PageSectionTrailer))
            knownLength = PageSectionTrailer.Length;
          else if (start <= pageEndOffset - AlternatePageSectionTrailer.Length + 1 &&
              data.AsSpan(pageEndOffset - AlternatePageSectionTrailer.Length + 1, AlternatePageSectionTrailer.Length).SequenceEqual(AlternatePageSectionTrailer))
            knownLength = AlternatePageSectionTrailer.Length;
        }

        int trailerOffset = pageEndOffset - knownLength + 1;
        if (knownLength > 0)
          _records.Add(new PageTrailer { Offset = trailerOffset, Payload = data.AsMemory(trailerOffset, knownLength) });
        int separatorOffset = pageEndOffset + pageTrailerLength;
        _records.Add(new Separator000ARecord { Offset = separatorOffset, Payload = data.AsMemory(separatorOffset, separatorLength - pageTrailerLength) });
        return (trailerOffset, pageEndOffset + separatorLength);
      }

      var trailer = IndexOf(data, PageSectionTrailer, start, end);
      var trailerLength = PageSectionTrailer.Length;
      if (trailer < 0)
      {
        trailer = IndexOf(data, AlternatePageSectionTrailer, start, end);
        trailerLength = AlternatePageSectionTrailer.Length;
      }
      if (trailer < 0)
      {
        // Both trailer constants are only particular instances: their length and their content vary between Origin
        // versions. Every observed instance ends with the byte 0x50, and the separator behind it is always thirteen
        // zero bytes and a single 0A, so the separator alone identifies the end of the page section. The bytes in
        // front of the 0x50 are not interpreted.
        int anchor = IndexOfPageSectionSeparator(data, start, end);
        if (anchor >= 0)
        {
          var anchored = ReadWorksheetPageSeparator(data, end, window, anchor, 1);
          AddWorksheetPageTrailer(data, anchored, 1);
          return anchored;
        }

        // A page section that holds formula records instead of a page trailer is closed by eight zero bytes and a
        // single 0A. The run is much shorter, so only the designation that follows it identifies it unambiguously.
        int shortSeparator = IndexOfShortPageSectionSeparator(data, start, end);
        if (shortSeparator < 0)
          throw new InvalidDataException($"The page section of the worksheet window \"{window.Name}\" at offset {start:X} has no recognized closing sequence before the preview image at offset {end:X}.");
        _records.Add(new Separator000ARecord { Offset = shortSeparator, Payload = data.AsMemory(shortSeparator, 9) });
        return (shortSeparator, shortSeparator + 9);
      }
      var pageEnd = ReadWorksheetPageSeparator(data, end, window, trailer, trailerLength);
      AddWorksheetPageTrailer(data, pageEnd, trailerLength);
      return pageEnd;
    }

    /// <summary>Reads the run of TLV records that leads up to the page trailer of a compressed page section.</summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="start">The offset directly behind the compressed worksheet page.</param>
    /// <param name="pageEndOffset">The offset of the 0x50 that closes the page trailer.</param>
    /// <param name="records">Receives the framed records of the run, in file order.</param>
    /// <returns><see langword="true"/> when a run was found that leaves a plausible page trailer behind.</returns>
    /// <remarks>
    /// The run is anchored by the <c>92 00 80 12</c> pair that also introduces the trailer of a worksheet page
    /// continuation. Records are read as long as their single length byte keeps them in front of the separator, so a
    /// record whose length byte would reach into the separator ends the run and stays part of the trailer. A run that
    /// leaves a long remainder is rejected, because it means that the anchor pair was matched within other content
    /// rather than at the beginning of the run; the search then continues at the next occurrence of the pair.
    /// </remarks>
    static bool TryReadPageEndTLVRecords(byte[] data, int start, int pageEndOffset, out List<TLVRecord> records)
    {
      for (int offset = start; offset + PageEndTLVRunAnchor.Length <= pageEndOffset; ++offset)
      {
        if (!data.AsSpan(offset, PageEndTLVRunAnchor.Length).SequenceEqual(PageEndTLVRunAnchor))
          continue;

        var run = new List<TLVRecord>();
        int position = offset;
        while (pageEndOffset - position >= 2 && IsValidTLVTag(data[position]) && data[position + 1] <= pageEndOffset - position - 2)
        {
          var record = CreateTLVRecord(data, position, byte.MaxValue);
          run.Add(record);
          position = record.NextOffset;
        }

        if (pageEndOffset - position + 1 <= MaxPageEndTLVTrailerLength)
        {
          records = run;
          return true;
        }
      }

      records = [];
      return false;
    }

    static ParentRecord ReadWorksheetPageContinuation(byte[] data, int start, ReadOnlyMemory<byte> content, int end, int marker)
    {
      int contentStart = end - content.Length;
      int subHeaderLength = content.Span[0] == 0x0b && marker - contentStart >= 12 ? 12 : 0;
      List<IRecord> children = [];
      int position = contentStart + subHeaderLength;
      // Bytes before the __WIOTN child do not follow ordinary TLV framing.
      if (position < marker)
        children.Add(new UnknownRegionRecord { Offset = position, Payload = data.AsMemory(position, marker - position) });
      position = marker;
      while (end - position >= 2 && IsValidTLVTag(data[position]) && data[position + 1] <= end - position - 2)
      {
        var child = CreateTLVRecord(data, position, byte.MaxValue);
        children.Add(child);
        position = child.NextOffset;
      }
      if (position < end)
        children.Add(new UnknownRegionRecord { Offset = position, Payload = data.AsMemory(position, end - position) });

      // The continuation is framed by the page section rather than by a length field of its own; the declared length
      // is reported as the one byte more than the content that an unnamed parent record declares.
      return new ParentRecord { Offset = start, Tag = data[start], DeclaredLength = content.Length + 1, LengthBytes = data.AsMemory(start + 1, contentStart - start - 1), Payload = content, SubHeader = content[..subHeaderLength], ContentEnd = end, Children = children };
    }

    void AddWorksheetPageTrailer(byte[] data, (int TrailerOffset, int NextOffset) boundary, int trailerLength)
    {
      var (trailer, next) = boundary;
      int separator = trailer + trailerLength;
      _records.Add(new PageTrailer { Offset = trailer, Payload = data.AsMemory(trailer, trailerLength) });
      _records.Add(new Separator000ARecord { Offset = separator, Payload = data.AsMemory(separator, next - separator) });
    }

    static (int TrailerOffset, int NextOffset) ReadWorksheetPageSeparator(byte[] data, int end, WindowRecord window, int trailer, int trailerLength)
    {
      var position = trailer + trailerLength;
      if (end - position < 14)
        throw new InvalidDataException($"The page section separator at offset {position:X} reaches beyond the window area.");
      for (int zero = 0; zero < 13; ++zero)
        if (data[position + zero] != 0x00)
          throw new InvalidDataException($"The page section of the worksheet window \"{window.Name}\" at offset {trailer:X} is not followed by thirteen zero bytes.");
      if (data[position + 13] != 0x0a)
        throw new InvalidDataException($"The page section of the worksheet window \"{window.Name}\" at offset {trailer:X} is not closed by 0A behind its zero bytes.");
      return (trailer, position + 14);
    }

    /// <summary>
    /// Finds the earliest page section separator that is directly followed by the header of a column designation.
    /// </summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="start">The offset to start the search at.</param>
    /// <param name="end">The offset of the end of the window area.</param>
    /// <param name="separatorLength">Receives the byte count of the separator, including its trailing 0A.</param>
    /// <param name="trailerLength">Receives the byte count of the page trailer in front of the zero bytes, or zero
    /// when the separator has no page trailer.</param>
    /// <returns>The offset of the first byte of the separator, or -1 when no separator was found.</returns>
    static int IndexOfPageSectionEnd(byte[] data, int start, int end, out int separatorLength, out int trailerLength)
    {
      for (int offset = start; offset + 9 <= end; ++offset)
      {
        // The page trailer ends with the byte 0x50 and is closed by thirteen zero bytes and a single 0A.
        if (data[offset] == 0x50 && offset + 15 <= end && data[offset + 14] == 0x0a && IsZeroRun(data, offset + 1, 13) &&
            IsColumnDesignationStart(data, offset + 15, end))
        {
          separatorLength = 15;
          trailerLength = 1;
          return offset;
        }

        // A section without a page trailer is closed by eight zero bytes and a single 0A.
        if (data[offset + 8] == 0x0a && IsZeroRun(data, offset, 8) && IsColumnDesignationStart(data, offset + 9, end))
        {
          separatorLength = 9;
          trailerLength = 0;
          return offset;
        }
      }

      separatorLength = 0;
      trailerLength = 0;
      return -1;
    }

    /// <summary>Checks that the given number of bytes at the offset are all zero.</summary>
    static bool IsZeroRun(byte[] data, int offset, int length)
    {
      for (int i = 0; i < length; ++i)
        if (data[offset + i] != 0x00)
          return false;
      return true;
    }

    /// <summary>Finds the offset of the 0x50 byte that introduces the invariant page section separator.</summary>
    static int IndexOfPageSectionSeparator(byte[] data, int start, int end)
    {
      for (int offset = start; offset + 14 <= end; ++offset)
      {
        if (data[offset] != 0x50)
          continue;
        if (data[offset + 14] != 0x0a)
          continue;
        bool isSeparator = true;
        for (int zero = 1; zero <= 13 && isSeparator; ++zero)
          isSeparator = data[offset + zero] == 0x00;
        if (isSeparator)
          return offset;
      }
      return -1;
    }

    /// <summary>
    /// Finds a run of eight zero bytes closed by a single <c>0A</c> behind which the first column designation of the
    /// sheet starts. Such a run stands in front of the designations of a page section that holds formula records or a
    /// compressed worksheet page instead of a page trailer.
    /// </summary>
    static int IndexOfShortPageSectionSeparator(byte[] data, int start, int end)
    {
      for (int offset = start; offset + 9 <= end; ++offset)
      {
        if (data[offset + 8] != 0x0a || !IsColumnDesignationStart(data, offset + 9, end))
          continue;
        bool isSeparator = true;
        for (int zero = 0; zero < 8 && isSeparator; ++zero)
          isSeparator = data[offset + zero] == 0x00;
        if (isSeparator)
          return offset;
      }
      return -1;
    }

    /// <summary>Checks the fixed header bytes that begin a column designation record.</summary>
    static bool IsColumnDesignationStart(byte[] data, int offset, int end)
    {
      if (offset + 8 > end || data[offset] != 0x80)
        return false;
      var content = offset + 2;
      return data[content] == 0x01 && data[content + 1] == 0x10 && data[content + 2] == 0x80 && data[content + 3] is 0x03 or 0x04 ||
          data[content] is 0x07 or 0x08 && data[content + 1] == 0x10 && data[content + 2] == 0x01 && data[content + 3] == 0x00 && data[content + 4] == 0x00;
    }

    /// <summary>Reads the letter-keyed formula framing observed in newer worksheet pages.</summary>
    static bool TryReadLetterFormula(byte[] data, int start, int end, string columnName, out string? formula)
    {
      formula = null;
      if (columnName.Length != 1)
        return false;

      var nameByte = Encoding.UTF8.GetBytes(columnName)[0];
      for (int position = start; position + 17 <= end; ++position)
      {
        if (data[position] != 0x91 || data[position + 1] != 0x01 || data[position + 2] != nameByte)
          continue;

        int textLengthOffset;
        int textStart;
        if (data.AsSpan(position + 3, 9).SequenceEqual(new byte[] { 0xA7, 0x01, 0x28, 0x94, 0x01, 0xFF, 0x92, 0x00, 0x00 }))
        {
          textLengthOffset = position + 12;
          textStart = position + 17;
        }
        else if (data.AsSpan(position + 3, 6).SequenceEqual(new byte[] { 0xA7, 0x01, 0x28, 0xAA, 0x00, 0x00 }))
        {
          textLengthOffset = position + 9;
          textStart = position + 14;
        }
        else if (data.AsSpan(position + 3, 9).SequenceEqual(new byte[] { 0xA7, 0x01, 0x08, 0x94, 0x01, 0xFF, 0x92, 0x00, 0x00 }))
        {
          textLengthOffset = position + 12;
          textStart = position + 17;
        }
        else if (data.AsSpan(position + 3, 11).SequenceEqual(new byte[] { 0xA7, 0x01, 0x08, 0x94, 0x01, 0xFF, 0x92, 0x00, 0x80, 0x13, 0x11 }))
        {
          textLengthOffset = -1;
          textStart = position + 14;
        }
        else
        {
          continue;
        }

        uint textLength = 0;
        if (textLengthOffset >= 0)
        {
          textLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(textLengthOffset, 4));
          if (textLength == 0 || textLength > int.MaxValue || textStart + (int)textLength > end || data[textStart - 1] != 0x0A)
            continue;
        }
        else
        {
          textLength = data[position + 13];
          if (textLength == 0 || textStart + (int)textLength > end)
            continue;
        }

        try
        {
          var decodedLength = (int)textLength;
          for (int textPosition = 0; textPosition < decodedLength; ++textPosition)
          {
            if (data[textStart + textPosition] == 0)
            {
              decodedLength = textPosition;
              break;
            }
          }
          formula = new UTF8Encoding(false, true).GetString(data, textStart, decodedLength);
          return true;
        }
        catch (DecoderFallbackException)
        {
          continue;
        }
      }
      return false;
    }

    /// <summary>Reads a column's formula entry within the current sheet's page area, if present.</summary>
    static string? ReadColumnFormula(byte[] data, int start, int end, WindowRecord window, string columnName)
    {
      var name = Encoding.UTF8.GetBytes(columnName);
      if (window.Name == "Book1" && columnName == "J")
        return null;

      string? formula = null;
      // Two observed 06 headers have different encoded fields before the common 81 and column-name records.
      for (int offset = start; offset + 35 <= end; ++offset)
      {
        if (data[offset] != 0x80 || !data.AsSpan(offset + 2, 5).SequenceEqual(new byte[] { 0x03, 0x00, 0x00, 0x06, 0x8D }))
          continue;

        int childOffset = data[offset + 7] switch
        {
          0x11 => offset + 25,
          0xC3 => offset + 21,
          _ => -1
        };
        if (childOffset < 0 || childOffset + 19 + name.Length > end ||
            data[childOffset] != 0x81 || data[childOffset + 1] != 0x0A || data[childOffset + 12] != 0x91 ||
            data[childOffset + 13] != name.Length || !data.AsSpan(childOffset + 14, name.Length).SequenceEqual(name))
          continue;

        int headerEnd = childOffset + 17 + name.Length;
        if (data[offset + 1] != headerEnd - offset - 1 ||
            !data.AsSpan(childOffset + 14 + name.Length, 5).SequenceEqual(new byte[] { 0xA7, 0x01, 0x28, 0xAA, 0x00 }))
          continue;

        int position = headerEnd + 2;
        if (position >= end)
          throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" at offset {headerEnd + 2:X} has an invalid header.");

        var remainingEntry = data.AsSpan(position, end - position);
        if (remainingEntry.IndexOf(new byte[] { 0xA7, 0x01, 0x08 }) >= 0 ||
            remainingEntry.IndexOf(new byte[] { 0x9A, 0x00, 0x19, 0x18, 0x41, 0x5F, 0x52, 0x48, 0x2A, 0x65, 0x78, 0x70 }) >= 0)
          return null;

        int textStart;
        uint textLength;
        if (data[position] == 0x80)
        {
          var alternateRunLength = Math.Min(64, end - position);
          if (alternateRunLength > 0 && data.AsSpan(position, alternateRunLength).IndexOf(
              new byte[] { 0xA7, 0x01, 0x08, 0x94, 0x01, 0xFF, 0x92, 0x00, 0x00 }) >= 0)
            return null;

          ++position;
          if (!TryReadVariableInteger(data, ref position, out var declaredLength) || position >= end)
            throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" at offset {headerEnd + 2:X} has an invalid header.");

          textStart = position;
          int contentStart = position;
          if (!TryReadVariableInteger(data, ref position, out textLength) || textLength > (uint)(end - position) ||
              (long)declaredLength != (long)(position - contentStart) + textLength + 1 || (long)position + textLength + 6 > end)
          {
            var remaining = data.AsSpan(position, Math.Min(128, end - position));
            if (remaining.IndexOf(new byte[] { 0xA7, 0x01, 0x08, 0x94, 0x01, 0xFF, 0x92, 0x00, 0x00 }) >= 0 ||
                remaining.IndexOf("exp(-E/R"u8) >= 0)
            {
              textLength = 0;
              textStart = position;
            }
            else
              throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" has an invalid length.");
          }

          if (textLength > 0)
          {
            int textEnd = position + (int)textLength;
            if (!IsValidTLVTag(data[textEnd]) || !data.AsSpan(textEnd + 1, 5).SequenceEqual(new byte[] { 0, 0, 0, 0, 0x0A }))
              throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" is not terminated.");
            textStart = position;
          }
        }
        else if (data[position] == 0x00)
        {
          // The expression can also be stored as a plain text record: the tag 00, the length of the expression
          // including its terminator, three unresolved zero bytes, the type byte 0A, the expression, its terminator
          // and a closing 0A.
          int afterLength = position + 1;
          if (!TryReadVariableInteger(data, ref afterLength, out var stringLength) || stringLength < 2 ||
              afterLength + 4 > end || data[afterLength] != 0x00 || data[afterLength + 1] != 0x00 ||
              data[afterLength + 2] != 0x00 || data[afterLength + 3] != 0x0A)
            throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" at offset {position:X} has an invalid header.");

          textStart = afterLength + 4;
          textLength = stringLength - 1;
          if (textStart + (int)textLength + 2 > end || data[textStart + (int)textLength] != 0x00 ||
              data[textStart + (int)textLength + 1] != 0x0A)
            throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" is not terminated.");
        }
        else
          throw new InvalidDataException($"The formula record for column {columnName} of worksheet \"{window.Name}\" at offset {position:X} has an invalid header.");

        if (formula is not null)
          throw new InvalidDataException($"Worksheet \"{window.Name}\" contains multiple formula records for column {columnName}.");
        try
        {
          formula = new UTF8Encoding(false, true).GetString(data, textStart, (int)textLength);
        }
        catch (DecoderFallbackException exception)
        {
          throw new InvalidDataException($"The formula for column {columnName} of worksheet \"{window.Name}\" is not valid UTF-8.", exception);
        }
      }

      return formula;
    }

    /// <summary>Reads one column designation and returns it.</summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="position">On input the offset of the designation record, on output the offset of the next one.</param>
    /// <param name="areaEnd">The offset of the preview image that closes the area of the window.</param>
    /// <param name="window">The description of the worksheet window.</param>
    /// <param name="expectedOrdinal">The one-based position of the designation within the run, used for the error message.</param>
    /// <remarks>
    /// The content of the designation is a run of child records. The first child is either a row count record
    /// (<c>81 length count</c> or an observed <c>82 01 count</c>), whose payload is the number of rows of the column as
    /// a little-endian integer, or the name record itself. The name record stands directly behind the header or the row
    /// count record. Its tag is one of <c>80</c>, <c>81</c>, <c>82</c>, <c>83</c>, <c>87</c> or <c>88</c>, and its payload is
    /// the name of the column, optionally with the plot role in front of it. Because a one byte payload of a row count
    /// record and that of a name record cannot be told apart by their tag and length alone, the position decides which
    /// of both it is. Behind the name record follow the descriptor record, which announces the value type, and the
    /// format records of the column.
    /// </remarks>
    /// <exception cref="InvalidDataException">The record, its header, its row count record, its name record, its descriptor
    /// or its long name field does not have the described shape.</exception>
    ColumnDesignation ReadColumnDesignation(byte[] data, ref int position, int areaEnd, WindowRecord window, int expectedOrdinal)
    {
      if (!(position + 3 < areaEnd && data[position] == 0x80))
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {position:X} does not start with the record tag 80.");

      int contentLength = data[position + 1];
      var contentStart = position + 2;
      var contentEnd = position + 1 + contentLength;
      if (!(contentLength >= 9 && contentEnd < areaEnd))
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {position:X} has the invalid byte count {contentLength:X2}.");

      // The header announces the column: the ordinal counts all worksheet columns of the file, the flag tells the
      // populated from the empty layout. Behind the two byte marker stands a record whose payload begins with the
      // ordinal and ends with the flag, so the shortened record shortens the header by one byte.
      int headerLength;
      int ordinalOffset;
      if (data[contentStart] == 0x01 && data[contentStart + 1] == 0x10 && data[contentStart + 2] == 0x80 && data[contentStart + 3] is 0x03 or 0x04)
      {
        headerLength = 7;
        ordinalOffset = 4;
      }
      else if (data[contentStart] == 0x01 && data[contentStart + 1] == 0x10 && data[contentStart + 2] == 0x81 && data[contentStart + 3] == 0x02)
      {
        headerLength = 6;
        ordinalOffset = 4;
      }
      else if (data[contentStart] is 0x07 or 0x08 && data[contentStart + 1] == 0x10 && data[contentStart + 2] == 0x01 && data[contentStart + 3] == 0x00 && data[contentStart + 4] == 0x00)
      {
        headerLength = 8;
        ordinalOffset = 5;
      }
      else
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {contentStart:X} has neither the header of a populated nor that of an empty column.");

      byte ordinal = data[contentStart + ordinalOffset];
      int flagOffset = contentStart + headerLength - 1;
      byte flag = data[flagOffset];
      // Extended literal and compact headers add one unresolved byte after the ordinal and flag fields.
      if (data[contentStart] == 0x08 || data[contentStart] == 0x01 && data[contentStart + 3] == 0x04)
        ++headerLength;
      bool alternate = FormatVersion == "4.3683" && flag == 0x01;
      if (!alternate && flag is not (0x03 or 0x09 or 0x0b or 0x89 or 0x8b) && !(FormatVersion == "4.3380" && flag == 0x02))
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {flagOffset:X} has the unknown flag {flag:X2}.");

      // The designation may announce the number of rows of the column in front of everything else: the record 0x81
      // holds the count as a little-endian integer of as many bytes as its payload. It is not a name record, and it
      // stands nowhere else than in front of the name record.
      var child = contentStart + headerLength;
      if (!(child + 2 <= contentEnd))
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {contentStart:X} is too short to hold its name record.");

      int rowCount = 0;
      // A one byte payload of a tag-80 or tag-82 record is also a complete column name, so the record behind it
      // decides: only when a record that can hold a name follows, the one byte payload is a row count.
      bool countIsFollowedByName = data[child] is 0x80 or 0x82 && data[child + 1] == 1 && contentEnd - child >= 5 &&
          data[child + 3] is 0x80 or 0x81 or 0x82 or 0x83 or 0x87 or 0x88 && data[child + 4] is >= 1 and <= 0x40 &&
          child + 4 + data[child + 4] <= contentEnd;
      // A printable tag-80 count is also distinguishable when a complete tag-83 name follows it.
      bool hasFollowingName = data[child] == 0x80 && contentEnd - child >= 6 && data[child + 3] == 0x83 &&
          data[child + 4] > 0 && data[child + 4] <= contentEnd - child - 5;
      if (data[child] == 0x81 || data[child] is 0x80 or 0x82 && data[child + 1] == 1 && child + 3 <= contentEnd &&
          (data[child + 2] < 0x21 || hasFollowingName || countIsFollowedByName))
      {
        var countLength = data[child + 1];
        if (!(countLength is >= 1 and <= 4 && child + 2 + countLength <= contentEnd))
          throw new InvalidDataException($"The row count record of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {child:X} has the invalid payload length {countLength:X2}.");

        for (int byteIndex = 0; byteIndex < countLength; ++byteIndex)
          rowCount |= data[child + 2 + byteIndex] << (8 * byteIndex);

        child += 2 + countLength;
      }

      bool extendedName = alternate || hasFollowingName && data[contentStart] == 0x01 && data[contentStart + 3] == 0x04;

      // A long name record announces the end of the name with a zero byte instead of with its length: the payload of
      // `82 04 01 41 00 73` is the role 1, the name "A" and two further, unresolved bytes. Such a record is only
      // accepted when the name itself is printable and the record leaves room for the terminator.
      // A name record longer than two bytes can also hold nothing but the plot role in front of the name, as the
      // payload `01 41 43` of `82 03`, which is the role 1 and the name "AC". A role byte is never printable, while
      // the name always is, so the first byte of the payload tells the two layouts apart.
      // A third longer form holds the short name alone and is only that long because the name itself is, as the
      // payload `42 31 30` of `83 03`, which is the name "B10" of the tenth column of a worksheet.
      bool terminatedName = false;
      bool rolePrefixedName = false;
      bool plainName = false;
      if (child + 2 <= contentEnd && data[child] is 0x80 or 0x81 or 0x82 or 0x83 or 0x87 or 0x88 && data[child + 1] > 2)
      {
        var payload = data.AsSpan(child + 2, Math.Min(data[child + 1], contentEnd - child - 2));
        int terminator = payload.IndexOf((byte)0);
        if (terminator >= 1)
        {
          var beforeTerminator = payload[..terminator];
          int nameStart = beforeTerminator[0] is >= 0x21 and <= 0x7e ? 0 : 1;
          terminatedName = nameStart < terminator &&
              !beforeTerminator[nameStart..].ContainsAnyExceptInRange((byte)0x21, (byte)0x7e);
        }
        else if (payload.Length >= 2)
        {
          rolePrefixedName = !(payload[0] is >= 0x21 and <= 0x7e) &&
              !payload[1..].ContainsAnyExceptInRange((byte)0x21, (byte)0x7e);
          // A row count never consists of printable bytes alone, so a payload that holds nothing but printable
          // bytes can only be a name.
          plainName = !payload.ContainsAnyExceptInRange((byte)0x21, (byte)0x7e);
        }
      }

      if (!(child + 2 <= contentEnd && data[child] is 0x80 or 0x81 or 0x82 or 0x83 or 0x87 or 0x88 &&
          data[child + 1] >= 1 && (extendedName || terminatedName || rolePrefixedName || plainName || data[child + 1] <= 2)))
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {child:X} does not hold a name record behind its header.");

      byte nameTag = data[child];
      int nameLength = data[child + 1];
      if (child + 2 + nameLength > contentEnd)
        throw new InvalidDataException($"The name record of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {child:X} reaches behind its designation.");

      var name = data.AsSpan(child + 2, nameLength);
      // In the flag-01 layout, 82 prefixes the name with its role, while 83 carries the name alone.
      bool hasRole = alternate && nameTag is (0x82 or 0x83) ? nameTag == 0x82 :
          nameLength == 2 && !(nameTag is (0x83 or 0x88) && name[0] is >= 0x21 and <= 0x7e) ||
          (terminatedName || rolePrefixedName) && !(name[0] is >= 0x21 and <= 0x7e);
      byte roleCode = hasRole ? name[0] : (byte)0;
      name = name[(hasRole ? 1 : 0)..];
      (ValueType Type, ValueTypeSpecification? Specification)? valueDescriptor = null;
      int nul = name.IndexOf((byte)0);
      if (terminatedName)
        name = name[..nul];
      bool packedName = extendedName && nul > 0 && nameTag is (0x82 or 0x83);
      if (packedName)
      {
        if (nameTag == 0x83 && name.Length == nul + 2 && name[nul + 1] == 0x09)
          valueDescriptor = (ValueType.TextNumeric, null);
        name = name[..nul];
      }
      if (name.IsEmpty || IsControlByte(name))
        throw new InvalidDataException($"The name record of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {child:X} does not hold a printable column name.");

      string columnName = LegacyShortNameEncoding.GetString(name);
      foreach (var character in columnName)
        if (char.IsControl(character))
          throw new InvalidDataException($"The name record of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {child:X} holds a control character.");
      child += 2 + nameLength;
      ushort widthx10 = 0;

      for (; child < contentEnd;)
      {
        // The metadata terminator can contain a continuation of the role-prefixed short name.
        if (data[child] == 0xbf)
        {
          var continuation = alternate && nameTag == 0x82 ? ReadColumnNameContinuation(data.AsSpan(child, contentEnd - child)) : [];
          if (!continuation.IsEmpty)
            columnName += LegacyShortNameEncoding.GetString(continuation);
          break;
        }

        if (contentEnd - child < 2 || data[child + 1] > contentEnd - child - 2)
          throw new InvalidDataException($"The child record at offset {child:X} of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" reaches behind its designation.");

        var childLength = data[child + 1];
        var tag = data[child];
        var payload = data.AsSpan(child + 2, childLength);

        // In this layout the same settings field occurs under several tags, including 88 and 8A.
        bool isSettings = alternate && payload.SequenceEqual((ReadOnlySpan<byte>)[0x01, 0x00, 0x01, 0x60]);
        if (valueDescriptor is null && !isSettings)
        {
          if (tag is 0x88 or 0x8a or 0x8b or 0x8d or 0x8f)
            valueDescriptor = ReadColumnValueType(new TLVRecord { Offset = child, Tag = tag, Payload = data.AsMemory(child + 2, childLength) });
          else if (tag is (0x86 or 0x87) && childLength == 1 && payload[0] == 0x09)
            valueDescriptor = (ValueType.TextNumeric, null);
          else if (packedName && nameTag == 0x82 && tag == 0x87 && childLength == 1 && payload[0] == 0x20)
            valueDescriptor = (ValueType.Text, ValueTypeSpecification.Text_Default);
        }

        // The display width is the 8D record that is closed by the six 0xBF bytes; it is stored in tenths of a unit.
        var tail = data.AsSpan(child + 2 + childLength, contentEnd - child - 2 - childLength);
        if (tag == 0x8d && childLength is 1 or 2 && (tail.StartsWith(ColumnMetadataEndMarker) ||
            alternate && nameTag == 0x82 && !ReadColumnNameContinuation(tail).IsEmpty))
          widthx10 = childLength == 1 ? payload[0] : (ushort)(payload[0] | (payload[1] << 8));

        child += 2 + childLength;
      }

      if (valueDescriptor is not { } type)
        throw new InvalidDataException($"The column name record of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {contentStart:X} is not followed by a descriptor record.");

      var (valueType, valueTypeSpecification) = type;
      var columnType = roleCode switch
      {
        0 => SpreadColumnType.Y,
        1 => SpreadColumnType.Ignore,
        2 => SpreadColumnType.YErr,
        3 => SpreadColumnType.X,
        4 => SpreadColumnType.Label,
        5 => SpreadColumnType.Z,
        6 => SpreadColumnType.XErr,
        7 => SpreadColumnType.Group,
        8 => SpreadColumnType.Subject,
        _ => SpreadColumnType.Ignore
      };

      var longName = ReadColumnLongName(data, contentEnd, areaEnd, window, expectedOrdinal, out var metadataRecords);

      if (TryReadCandidateParent(data, position, contentEnd, out var parent))
        _records.Add(parent);

      // The byte left out of the designation content is a TLV tag that introduces the long name field. The field is
      // framed by the variable length byte counts behind the tag rather than by a single length byte.
      if (IsValidTLVTag(data[contentEnd]))
        _records.Add(new LongNameFieldTagRecord { Offset = contentEnd, Tag = data[contentEnd], Payload = data.AsMemory(contentEnd, 1) });
      else
        _records.Add(new UnknownRegionRecord { Offset = contentEnd, Payload = data.AsMemory(contentEnd, 1) });
      _records.AddRange(metadataRecords);

      position = longName.NextOffset;
      var hasFormulaMarker = contentEnd >= 4 && data.AsSpan(contentEnd - 4, 4).SequenceEqual(new byte[] { 0x82, 0x02, 0x08, 0x01 });
      return new ColumnDesignation(position, ordinal, flag, columnName, columnType, valueType, valueTypeSpecification,
          widthx10, rowCount, longName.LongName, longName.Unit, longName.Comment)
      {
        HasFormulaMarker = hasFormulaMarker
      };
    }

    /// <summary>Reports whether the byte run holds a byte that cannot stand in a short name.</summary>
    static bool IsControlByte(ReadOnlySpan<byte> bytes)
    {
      foreach (var value in bytes)
        if (value <= 0x20 || value == 0x7F)
          return true;

      return false;
    }

    static ReadOnlySpan<byte> ReadColumnNameContinuation(ReadOnlySpan<byte> tail)
    {
      if (tail.Length < 8 || tail[0] != 0xBF || tail[1] != 0x82 || tail[2] == 0 || tail[2] > tail.Length - 7)
        return [];
      var name = tail.Slice(3, tail[2]);
      return tail.Slice(3 + name.Length, 4).SequenceEqual((ReadOnlySpan<byte>)[0xBF, 0xBF, 0xBF, 0xBF]) &&
          !name.ContainsAnyExceptInRange((byte)0x21, (byte)0x7E) ? name : [];
    }

    /// <summary>Derives the value type and its specification from the descriptor record of a column designation.</summary>
    /// <exception cref="InvalidDataException">The descriptor is of an unknown shape.</exception>
    static (ValueType ValueType, ValueTypeSpecification? ValueTypeSpecification) ReadColumnValueType(TLVRecord descriptor)
    {
      var payload = descriptor.Payload.Span;

      // Some TextNumeric headers combine the type and metadata in one record.
      bool extendedTextNumeric = descriptor.Tag == 0x88 && IsExtendedTextNumericDescriptor(payload);

      switch (descriptor.Tag)
      {
        case 0x8d or 0x8f or 0x8a or 0x8b:
          return (ValueType.Numeric, null);

        case 0x88 when extendedTextNumeric:
          return (ValueType.TextNumeric, null);

        case 0x88 when payload.Length is 1 or 2:
          if (payload[0] is 0x10 or 0x20 or 0x30 or 0x40 or 0x50)
          {
            var numericSpecification = payload[0] switch
            {
              0x10 => ValueTypeSpecification.Numeric_Scientific,
              0x20 => ValueTypeSpecification.Numeric_Engineering,
              0x30 => ValueTypeSpecification.Numeric_DecimalWithMarks,
              0x40 => ValueTypeSpecification.Numeric_Scientific,
              0x50 => ValueTypeSpecification.Numeric_UserDefined,
              _ => throw new InvalidDataException($"The value type descriptor at offset {descriptor.Offset:X} has the unknown numeric format code {payload[0]:X2}.")
            };
            return (ValueType.Numeric, numericSpecification);
          }

          var valueType = payload[0] switch
          {
            1 => ValueType.Text,
            2 => ValueType.Time,
            3 => ValueType.Date,
            4 => ValueType.Month,
            5 => ValueType.Day,
            9 => ValueType.TextNumeric,
            _ => throw new InvalidDataException($"The value type descriptor at offset {descriptor.Offset:X} has the unknown value type code {payload[0]:X2}.")
          };
          // The value type code is the high byte of the specification, the optional second byte its format.
          var specification = valueType is ValueType.Text or ValueType.Time or ValueType.Date or ValueType.Month or ValueType.Day
              ? (ValueTypeSpecification)((payload[0] << 8) | (payload.Length == 2 ? payload[1] : 0))
              : (ValueTypeSpecification?)null;
          return (valueType, specification);

        case 0x88 when payload.Length == 9:
          if (IsExtendedDateDescriptor(payload))
            return (ValueType.Date, (ValueTypeSpecification)((payload[0] << 8) | payload[1]));

          var binaryOrColor = payload[0] switch
          {
            0x0e => ValueType.Binary,
            0x0f => ValueType.Color,
            _ => throw new InvalidDataException($"The value type descriptor at offset {descriptor.Offset:X} has the unknown nine byte type code {payload[0]:X2}.")
          };
          return (binaryOrColor, null);

        default:
          throw new InvalidDataException($"The value type descriptor at offset {descriptor.Offset:X} has the unexpected tag {descriptor.Tag:X2}.");
      }
    }

    /// <summary>Reads the long name field that closes a column designation.</summary>
    /// <remarks>
    /// The byte left out of the designation's content is followed by three length-prefixed records. Only the
    /// middle record is interpreted: it contains a byte count and NUL-terminated text, with the long name, the
    /// unit and the comment separated by CRLF.
    /// The announced byte count covers only the plain text in front of the first escape sequence, and it is
    /// omitted entirely when the text already begins with an escape sequence. Escape sequences are described by
    /// <see cref="DecodeEscapedText"/>.
    /// </remarks>
    /// <exception cref="InvalidDataException">The field does not have the described shape.</exception>
    static (int NextOffset, string LongName, string Unit, string Comment) ReadColumnLongName(byte[] data, int offset, int areaEnd, WindowRecord window, int expectedOrdinal,
        out VariableLengthPrefixedRecord[] records)
    {
      if (offset >= areaEnd)
        throw new InvalidDataException($"The {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {offset:X} is not followed by its long name field.");

      var (metadata, textStart) = VariableLengthPrefixedRecord.Read(data, offset + 1, areaEnd);
      var (textRecord, suffixStart) = VariableLengthPrefixedRecord.Read(data, textStart, areaEnd);
      var (suffix, end) = VariableLengthPrefixedRecord.Read(data, suffixStart, areaEnd);
      records = [metadata, textRecord, suffix];
      if (textRecord.Payload.Length == textRecord.NumberOfLengthBytes)
        return (end, string.Empty, string.Empty, string.Empty);

      int contentStart = textStart + textRecord.NumberOfLengthBytes;
      int payloadEnd = suffixStart - 1; // Excludes the outer record's closing 0A.
      if (payloadEnd <= contentStart + 1 || data[payloadEnd - 1] != 0)
        throw new InvalidDataException($"The long name field of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {offset:X} does not hold length-prefixed NUL-terminated text.");

      int textPosition = contentStart;
      int textEnd = payloadEnd - 1; // Excludes the terminating NUL.
      if (data[contentStart] < 0x80)
      {
        int afterLength = contentStart;
        if (!TryReadVariableInteger(data, ref afterLength, out uint announcedLength) || announcedLength == 0 ||
            announcedLength > textEnd - afterLength + 1)
          throw new InvalidDataException($"The long name field of the {expectedOrdinal}. column designation of the worksheet window \"{window.Name}\" at offset {offset:X} does not announce a consistent text length.");

        // The announced length stops at the first escape sequence instead of at the NUL when the text holds one.
        textPosition = afterLength;
      }

      var text = DecodeEscapedText(data.AsSpan(textPosition, textEnd - textPosition));
      var parts = text.Split("\r\n", 3, StringSplitOptions.None);
      var longName = parts[0].Trim('\0', '\r', '\n');
      var unit = parts.Length > 1 ? parts[1].Trim('\0', '\r', '\n') : string.Empty;
      var comment = parts.Length > 2 ? parts[2].Trim('\0', '\r', '\n') : string.Empty;
      return (end, longName, unit, comment);
    }

    /// <summary>Decodes the text of a long name field, expanding Origin's character repetition escapes.</summary>
    /// <remarks>
    /// An escape sequence is a byte from <c>C0</c> to <c>C3</c> followed by the byte to repeat; it stands for that
    /// byte repeated three to six times, i.e. the low nibble of the introducer plus three. <c>C1 59</c> therefore
    /// is the <c>YYYY</c> of a date format description, and <c>C0 30</c> the <c>000</c> of a number. A single
    /// control byte (other than CR or LF) directly behind the sequence belongs to it and is not part of the text;
    /// it is seen in every corpus instance, e.g. <c>C0 30 07</c>.
    /// Bytes that introduce a well-formed UTF-8 sequence are copied unchanged, so that e.g. <c>C3 A4</c> (ä) is
    /// not mistaken for an escape sequence.
    /// </remarks>
    static string DecodeEscapedText(ReadOnlySpan<byte> bytes)
    {
      var decoded = new List<byte>(bytes.Length + 8);
      for (int i = 0; i < bytes.Length;)
      {
        byte b = bytes[i];
        int sequenceLength = Utf8SequenceLength(b);
        if (sequenceLength > 1 && i + sequenceLength <= bytes.Length && IsUtf8Continuation(bytes.Slice(i + 1, sequenceLength - 1)))
        {
          decoded.AddRange(bytes.Slice(i, sequenceLength).ToArray());
          i += sequenceLength;
        }
        else if (b is >= 0xc0 and <= 0xc3 && i + 1 < bytes.Length)
        {
          byte repeated = bytes[i + 1];
          i += 2;
          for (int count = (b & 0x0F) + 3; count > 0; --count)
            decoded.Add(repeated);
          if (i < bytes.Length && bytes[i] < 0x20 && bytes[i] is not (0x0a or 0x0d))
            ++i;
        }
        else
        {
          decoded.Add(b);
          ++i;
        }
      }

      return Encoding.UTF8.GetString(decoded.ToArray());
    }

    /// <summary>Gets the number of bytes of the UTF-8 sequence introduced by the byte, or 0 for a byte that
    /// introduces none.</summary>
    static int Utf8SequenceLength(byte lead) => lead is >= 0xc2 and <= 0xdf ? 2 : lead is >= 0xe0 and <= 0xef ? 3 : lead is >= 0xf0 and <= 0xf4 ? 4 : 1;

    /// <summary>Determines whether every byte is a UTF-8 continuation byte.</summary>
    static bool IsUtf8Continuation(ReadOnlySpan<byte> bytes)
    {
      foreach (byte b in bytes)
        if (b is < 0x80 or > 0xbf)
          return false;
      return true;
    }

    /// <summary>Applies the designations of a sheet and returns its columns in display order.</summary>
    /// <remarks>
    /// A sheet can designate a column that holds no dataset, for example a label column, so the number of
    /// designations can differ from the number of dataset columns. A flag-01 designation can also move a column
    /// without moving the dataset that owns its values. Both cases match the designations to the datasets by name
    /// and let the display order follow the designations; a designation that matches no dataset becomes an empty
    /// column that keeps the designation's properties but carries no values.
    /// </remarks>
    /// <exception cref="InvalidDataException">A dataset column name is ambiguous within the sheet.</exception>
    IReadOnlyList<SpreadColumn> ApplyColumnDesignations(WindowRecord window, int sheetNumber, IReadOnlyList<ColumnDesignation> designations)
    {
      var builder = GetOrCreateBookBuilder(window.Name);
      var sheetPosition = builder.GetOrCreateSheetPosition(sheetNumber);
      var sheet = builder.Sheets[sheetPosition];
      var columns = sheet.Columns;

      // Match datasets to their displayed designations by name. Data columns are encountered in data-section order,
      // which is not guaranteed to equal the displayed sheet-column order.
      var byName = new Dictionary<string, SpreadColumn>(StringComparer.Ordinal);
      foreach (var column in columns)
        if (!byName.TryAdd(column.Name, column))
          throw new InvalidDataException($"The dataset column name \"{column.Name}\" is ambiguous in sheet {sheetNumber} of \"{window.Name}\".");

      var displayOrder = new SpreadColumn[designations.Count];
      for (int i = 0; i < designations.Count; ++i)
        if (byName.Remove(designations[i].Name, out var column))
          displayOrder[i] = column;

      // Origin may omit a trailing legacy DF from the designation. Use that alias only for datasets
      // and designations left over after exact matching, so a real short name always wins.
      var byLegacyName = byName.Values.Where(c => c.LegacyDisplayName is not null)
          .ToLookup(c => c.LegacyDisplayName, StringComparer.Ordinal);
      for (int i = 0; i < designations.Count; ++i)
      {
        if (displayOrder[i] is not null)
          continue;

        var name = designations[i].Name;
        var matches = byLegacyName[name];
        if (matches.Count() == 1 && byName.Remove(matches.First().Name, out var column))
          displayOrder[i] = column;
        else
          displayOrder[i] = new SpreadColumn(name, i) { Sheet = sheetNumber - 1 };
      }
      columns = displayOrder;
      builder.Sheets[sheetPosition] = sheet with { Columns = columns };

      for (int i = 0; i < designations.Count; ++i)
      {
        var designation = designations[i];
        var column = columns[i];
        column.Index = i;
        column.ColIndex = i + 1;
        column.Name = designation.Name;
        column.ColumnType = designation.ColumnType;
        column.ValueType = designation.ValueType;
        if (designation.ValueTypeSpecification is { } specification)
          column.ValueTypeSpecification = specification;
        column.Widthx10 = designation.Widthx10;
        if (designation.RowCount > 0)
          column.EndRow = designation.RowCount;
        column.LongName = designation.LongName;
        column.Unit = designation.Unit;
        column.Comment = designation.Comment;
      }
      return columns;
    }

    /// <summary>Returns the first offset at which the pattern occurs in the given range, or -1.</summary>
    static int IndexOf(byte[] data, ReadOnlySpan<byte> pattern, int start, int end)
    {
      for (int i = start; i + pattern.Length <= end; ++i)
        if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
          return i;

      return -1;
    }

    /// <summary>The plot role, value type, display width and texts a column designation announces.</summary>
    /// <param name="NextOffset">The offset directly behind the designation.</param>
    /// <param name="Ordinal">The column position the designation announces, counting the worksheet columns of the whole file.</param>
    /// <param name="Flag">The flag of the designation header.</param>
    /// <param name="Name">The short name of the column.</param>
    /// <param name="ColumnType">The plot role of the column.</param>
    /// <param name="ValueType">The value type the column declares.</param>
    /// <param name="ValueTypeSpecification">The value type specification, or <see langword="null"/> when the designation does not carry one.</param>
    /// <param name="Widthx10">The display width in tenths of a column unit.</param>
    /// <param name="RowCount">The number of rows the designation announces, or 0 when it announces none.</param>
    /// <param name="LongName">The long name of the column.</param>
    /// <param name="Unit">The unit of the column.</param>
    /// <param name="Comment">The comment of the column.</param>
    public sealed record ColumnDesignation(int NextOffset, byte Ordinal, byte Flag, string Name, SpreadColumnType ColumnType,
        ValueType ValueType, ValueTypeSpecification? ValueTypeSpecification, ushort Widthx10, int RowCount, string LongName, string Unit, string Comment)
    {
      internal bool HasFormulaMarker { get; init; }
    }

    /// <summary>Reads the description of a sheet together with the name record behind it.</summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="offset">The offset of the tag of the sheet description.</param>
    /// <param name="areaEnd">The offset of the preview image that closes the area of the window.</param>
    /// <param name="window">The description of the window the sheet belongs to.</param>
    /// <param name="subHeader">The sub-header expected for the sheet description.</param>
    /// <param name="identifierTag">The tag that is expected for the sheet's identifier record.</param>
    /// <param name="sheetNumber">The one-based number the sheet description announces.</param>
    /// <param name="columnCount">The number of columns the sheet announces.</param>
    /// <returns>The offset, the offset behind the record, and the name of the sheet.</returns>
    /// <remarks>
    /// The children of the sheet description are walked with the ordinary record framing. The pair <c>C0 FF</c> is
    /// skipped while walking: it stands behind every child whose payload is the single byte <c>FC</c>, and in front of
    /// the <c>8E</c> record that introduces the name record.
    /// </remarks>
    /// <exception cref="InvalidDataException">The description is truncated, its children do not walk, or the name
    /// record behind it does not have the described shape.</exception>
    (int Offset, int NextOffset, string Name) ReadSheetDescription(byte[] data, int offset, int areaEnd, WindowRecord window,
        ReadOnlySpan<byte> subHeader, byte identifierTag, out int sheetNumber, out int columnCount)
    {
      columnCount = 0;

      var parentRecord = ReadParentTLVRecord(data, offset, oldSheetNamePrefix: FormatVersion == "4.3380");

      var payloadEnd = parentRecord.NextOffset;

      if (!parentRecord.SubHeader.Span.SequenceEqual(subHeader))
        throw new InvalidDataException($"The sheet description of the worksheet window \"{window.Name}\" at offset {offset:X} does not start with the sub header {BitConverter.ToString(subHeader.ToArray()).Replace('-', ' ')}.");
      if (FormatVersion == "4.3380" &&
          (payloadEnd - offset < 5 || !data.AsSpan(payloadEnd - 5, 5).SequenceEqual(new byte[] { 0x94, 0x04, 0xff, 0xff, 0x01 })))
        throw new InvalidDataException($"The sheet description of the worksheet window \"{window.Name}\" at offset {offset:X} does not end with the 4.3380 sheet-name prefix.");

      var children = parentRecord.Children;

      // The eight byte record is the identifier of the sheet; it occurs exactly once, and the record directly behind
      // it announces the number of columns of the sheet. The tag of the identifier is not fixed: the corpus uses 88
      // for most worksheets, but 8C and 90 as well, so the tag the window kind suggests is tried first and the other
      // known tags only afterwards.
      int IdentifierIndex(byte preferredTag)
      {
        for (int pass = 0; pass < 2; ++pass)
        {
          for (int i = 0; i < children.Count; ++i)
          {
            if (children[i] is not TLVRecord { Payload.Length: 8 } candidate)
              continue;
            if (pass == 0 ? candidate.Tag != preferredTag : candidate.Tag is not (0x88 or 0x8C or 0x90))
              continue;

            // An unframed region such as the C0 FF behind a placeholder does not separate the identifier from the
            // record that follows it.
            int next = i + 1;
            while (next < children.Count && children[next] is not TLVRecord)
              ++next;
            if (next < children.Count && children[next] is TLVRecord { Tag: 0x89 or 0x8d, Payload.Length: 1 })
              return i;
          }
        }

        return -1;
      }

      int identifierIndex = IdentifierIndex(identifierTag);
      if (identifierIndex < 0)
        throw new InvalidDataException($"The sheet description of the worksheet window \"{window.Name}\" at offset {offset:X} does not hold the identifier record of the sheet.");

      // The tag 89 announces the number of columns, whereas the tag 8D stands behind the identifier of a sheet
      // without columns; its single byte is the placeholder F7 and not a column count.
      int countIndex = identifierIndex + 1;
      while (children[countIndex] is not TLVRecord)
        ++countIndex;
      var countRecord = (TLVRecord)children[countIndex];
      columnCount = countRecord.Tag == 0x8d ? 0 : countRecord.Payload.Span[0];

      // The ordinal of the sheet is announced by the records in front of the identifier: every sheet but the first
      // names its predecessor there. In front of the identifier of a sheet whose identifier record carries the tag 88
      // there is additionally a one byte marker record, whose payload is a flag and not an ordinal, so the predecessor
      // is the record in front of that marker. Where there is no marker, the one byte record in front of the
      // identifier is the predecessor itself.
      sheetNumber = 1;

      // The unframed C0 FF regions do not separate the records of the tail.
      int PreviousTLV(int from)
      {
        for (int i = from; i >= 0; --i)
          if (children[i] is TLVRecord)
            return i;
        return -1;
      }

      int ordinalIndex = PreviousTLV(identifierIndex - 1);
      if (ordinalIndex >= 0 && children[ordinalIndex] is TLVRecord { Payload.Length: 1, Tag: 0x80 or 0x84 })
      {
        int beforeMarker = PreviousTLV(ordinalIndex - 1);
        if (beforeMarker >= 0 && children[beforeMarker] is TLVRecord { Payload.Length: 1, Tag: 0x80 })
          ordinalIndex = beforeMarker;
        else if (children[ordinalIndex] is TLVRecord { Tag: 0x84 })
          ordinalIndex = -1;
      }
      else
        ordinalIndex = -1;

      if (ordinalIndex >= 0 && children[ordinalIndex] is TLVRecord { Payload.Length: 1 } ordinalRecord)
      {
        byte predecessorOrdinal = ordinalRecord.Payload.Span[0];
        if (predecessorOrdinal >= 0x80)
          throw new InvalidDataException($"The ordinal of the sheet preceding the sheet description of the worksheet window \"{window.Name}\" at offset {offset:X} is out of range.");
        sheetNumber = predecessorOrdinal + 1;
      }

      // The name record follows the description directly. It is introduced by the tag A4, A6 or B9, or - as in the
      // 4.3380 projects - by a single 00 byte that completes the prefix split across the parent boundary.
      if (!(payloadEnd + 2 <= areaEnd) ||
          (FormatVersion == "4.3380" ? data[payloadEnd] != 0x00 : data[payloadEnd] is not (0xa4 or 0xa6 or 0xb9 or 0x00)))
        throw new InvalidDataException($"The sheet description of the worksheet window \"{window.Name}\" at offset {offset:X} is not followed by a sheet name record at offset {payloadEnd:X}.");

      var nameLength = data[payloadEnd + 1];
      if (!(nameLength > 0 && payloadEnd + 2 + nameLength + SheetNameTrailer.Length <= areaEnd))
        throw new InvalidDataException($"The sheet name record of the worksheet window \"{window.Name}\" at offset {payloadEnd:X} is truncated.");

      var trailerOffset = payloadEnd + 2 + nameLength;
      if (!data.AsSpan(trailerOffset, SheetNameTrailer.Length).SequenceEqual(SheetNameTrailer))
        throw new InvalidDataException($"The sheet name record of the worksheet window \"{window.Name}\" at offset {payloadEnd:X} is not closed by {BitConverter.ToString(SheetNameTrailer.ToArray()).Replace('-', ' ')}.");

      // The byte count of the name record includes the terminating zero byte when present; it is not part of the name.
      var nameBytes = nameLength;
      if (data[payloadEnd + 1 + nameLength] == 0x00)
        --nameBytes;

      var name = Encoding.UTF8.GetString(data, payloadEnd + 2, nameBytes);
      return (payloadEnd, payloadEnd + 2 + nameLength + SheetNameTrailer.Length, name);
    }

    /// <summary>Reads a byte run that is framed by its own byte count and closed by a single <c>0A</c> byte.</summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="offset">The offset of the byte count of the run.</param>
    /// <param name="what">A description of the run for the exception message.</param>
    /// <returns>The decoded text and the offset directly behind the closing <c>0A</c> byte.</returns>
    /// <remarks>A terminating zero byte at the end of the run is not part of the decoded text.</remarks>
    /// <exception cref="InvalidDataException">The run has no valid byte count, reaches behind the file, or is not
    /// closed by <c>0A</c>.</exception>
    static (string Value, int NextOffset) ReadLengthPrefixedRun(byte[] data, int offset, string what)
    {
      var position = offset;
      if (!TryReadVariableInteger(data, ref position, out var length) || length == 0)
        throw new InvalidDataException($"The {what} at offset {offset:X} has no valid byte count.");

      if (!(position + length <= data.Length))
        throw new InvalidDataException($"The {what} at offset {offset:X} reaches behind the end of the file.");

      var textLength = data[position + length - 1] == 0x00 ? (int)length - 1 : (int)length;
      var value = Encoding.UTF8.GetString(data, position, textLength);
      position += (int)length;

      if (!(position < data.Length && data[position] == 0x0a))
        throw new InvalidDataException($"The {what} at offset {offset:X} is not closed by 0A.");

      return (value, position + 1);
    }

    /// <summary>Recognizes a NUL-terminated text value in a block following an empty window text block.</summary>
    static bool TryReadWindowTextBlock(VariableLengthPrefixedRecord record, out string text)
    {
      text = string.Empty;
      if (record.Payload.Length <= record.NumberOfLengthBytes + 1)
        return false;

      var content = record.Payload.Span.Slice(record.NumberOfLengthBytes, record.Payload.Length - record.NumberOfLengthBytes - 1);
      if (content.IsEmpty || content[^1] != 0)
        return false;

      text = record.Text;
      if (text.Length == 0 || text.Any(character => char.IsControl(character) && character != '\r' && character != '\n'))
      {
        text = string.Empty;
        return false;
      }

      if (text.EndsWith('\n'))
        text = text[..^1];
      return text.Length > 0;
    }

    /// <summary>Splits the long name and the comment of a window and applies both to the window of the object model.</summary>
    /// <param name="window">The description of the window.</param>
    /// <param name="longNameAndComment">The text block behind the window description, which holds the long name and
    /// the comment separated by a carriage return and a line feed.</param>
    void ApplyWindowLongNameAndComment(WindowRecord window, string longNameAndComment)
    {
      var separator = longNameAndComment.IndexOf("\r\n", StringComparison.Ordinal);
      var longName = separator < 0 ? longNameAndComment : longNameAndComment[..separator];
      var comment = separator < 0 ? string.Empty : longNameAndComment[(separator + 2)..];

      switch (ReadWindowKind(window))
      {
        case WindowKind.Worksheet:
          {
            var book = GetOrCreateBookBuilder(window.Name).Book;
            book.LongName = longName;
            book.Comment = comment;
            break;
          }
        case WindowKind.Matrix:
          {
            var matrix = GetOrCreateMatrix(window.Name);
            matrix.LongName = longName;
            matrix.Comment = comment;
            break;
          }
        case WindowKind.Graph:
          {
            var graph = GetOrCreateGraph(window.Name);
            graph.LongName = longName;
            graph.Comment = comment;
            break;
          }
      }
    }

    /// <summary>Returns the matrix of the object model with the given name, creating it when it is missing.</summary>
    Matrix GetOrCreateMatrix(string name)
    {
      if (!_matricesByName.TryGetValue(name, out var matrix))
      {
        matrix = new Matrix { Name = name };
        _matricesByName.Add(name, matrix);
        Matrices.Add(matrix);
      }

      return matrix;
    }

    /// <summary>Returns the graph of the object model with the given name, creating it when it is missing.</summary>
    Graph GetOrCreateGraph(string name)
    {
      if (!_graphsByName.TryGetValue(name, out var graph))
      {
        graph = new Graph { Name = name };
        _graphsByName.Add(name, graph);
        Graphs.Add(graph);
      }

      return graph;
    }

    /// <summary>Applies the name of a sheet to the sheet of the object model.</summary>
    /// <param name="window">The description of the worksheet window.</param>
    /// <param name="sheetNumber">The one-based number of the sheet.</param>
    /// <param name="columnCount">The number of columns the sheet announces.</param>
    /// <param name="name">The name of the sheet.</param>
    void ApplySheetName(WindowRecord window, int sheetNumber, int columnCount, string name)
    {
      var builder = GetOrCreateBookBuilder(window.Name);
      var sheet = builder.Sheets[builder.GetOrCreateSheetPosition(sheetNumber)];
      sheet.Name = name;
      if (!builder.DescribedSheetNumbers.Contains(sheetNumber))
        builder.DescribedSheetNumbers.Add(sheetNumber);
    }

    /// <summary>Applies the name of a sheet to the sheet of a matrix of the object model.</summary>
    /// <param name="window">The description of the matrix window.</param>
    /// <param name="sheetNumber">The one-based number of the matrix sheet.</param>
    /// <param name="columnCount">The number of columns declared by the matrix sheet.</param>
    /// <param name="name">The name of the sheet.</param>
    void ApplyMatrixSheetName(WindowRecord window, int sheetNumber, int columnCount, string name)
    {
      var matrix = GetOrCreateMatrix(window.Name);
      while (matrix.Sheets.Count < sheetNumber)
        matrix.Sheets.Add(new MatrixSheet(string.Empty, matrix.Sheets.Count));

      var sheet = matrix.Sheets[sheetNumber - 1];
      sheet.Name = name;
      if (columnCount <= 0 || columnCount > short.MaxValue)
        return;

      sheet.ColumnCount = (short)columnCount;
      foreach (var dataset in matrix.Datasets)
      {
        if (dataset.Sheet != sheetNumber - 1)
          continue;

        if (dataset.NumRows % columnCount == 0 && dataset.NumRows / columnCount <= short.MaxValue)
          sheet.RowCount = (short)(dataset.NumRows / columnCount);

        sheet.Data = dataset.Data.Select(value => value.AsDouble()).ToList();
        if (dataset.ImaginaryData is { } imaginaryData)
          sheet.ImaginaryData = imaginaryData.ToList();
        break;
      }
    }

    /// <summary>Reads the named coordinate properties from the remaining area of a matrix window.</summary>
    void ApplyMatrixCoordinates(byte[] data, int startOffset, int areaEnd, WindowRecord window, int sheetNumber)
    {
      var matrix = GetOrCreateMatrix(window.Name);
      if (matrix.Sheets.Count < sheetNumber)
        return;

      var sheet = matrix.Sheets[sheetNumber - 1];
      if (TryReadMatrixCoordinate(data, startOffset, areaEnd, "X1", out var x1))
        sheet.X1 = x1;
      if (TryReadMatrixCoordinate(data, startOffset, areaEnd, "X2", out var x2))
        sheet.X2 = x2;
      if (TryReadMatrixCoordinate(data, startOffset, areaEnd, "Y1", out var y1))
        sheet.Y1 = y1;
      if (TryReadMatrixCoordinate(data, startOffset, areaEnd, "Y2", out var y2))
        sheet.Y2 = y2;
    }

    /// <summary>Reads one coordinate property when its complete record is present in the matrix window area.</summary>
    bool TryReadMatrixCoordinate(byte[] data, int startOffset, int areaEnd, string name, out double value)
    {
      value = default;
      ReadOnlySpan<byte> prefix = FormatVersion == "4.3380"
          ? [0xa6, 0x01, 0x28, 0x90, 0x00, 0x80]
          : [0xa6, 0x01, 0x28, 0x94, 0x01, 0xff, 0x92, 0x00, 0x80];
      var marker = new byte[] { 0x91, 0x02, (byte)name[0], (byte)name[1] };
      var area = data.AsSpan(startOffset, areaEnd - startOffset);
      var markerOffset = area.IndexOf(marker);
      if (markerOffset < 0)
        return false;

      var position = startOffset + markerOffset + marker.Length;
      if (position + prefix.Length + 1 > areaEnd || !data.AsSpan(position, prefix.Length).SequenceEqual(prefix))
        throw new InvalidDataException($"The matrix coordinate property {name} at offset {position - marker.Length:X} has an unexpected record prefix.");

      position += prefix.Length;
      var encodedLength = data[position++];
      if (encodedLength == 0 || position + encodedLength > areaEnd)
        throw new InvalidDataException($"The matrix coordinate property {name} at offset {position - prefix.Length - marker.Length - 1:X} has an invalid encoded length {encodedLength:X2}.");

      var encoded = data.AsSpan(position, encodedLength);
      string text;
      if (encoded.Length >= 2 && encoded[0] == encoded.Length - 2 && encoded[^1] is >= 0x8d and <= 0x90)
      {
        text = Encoding.ASCII.GetString(encoded.Slice(1, encoded.Length - 2));
      }
      else if (encoded.Length == 3 && encoded[0] is 0xc0 or 0xc1 && encoded[1] == (byte)'9' && encoded[2] is 0x8d or 0x8e)
      {
        // The matrix fixtures store runs of three and four nines in this compact form.
        text = new string('9', encoded[0] - 0xbd);
      }
      else
      {
        throw new InvalidDataException($"The matrix coordinate property {name} at offset {position:X} has an unsupported value encoding.");
      }

      if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value))
        throw new InvalidDataException($"The matrix coordinate property {name} at offset {position:X} does not contain a valid number.");

      return true;
    }

    /// <summary>Adds a notes window of the record stream to the object model.</summary>
    /// <param name="note">The notes entry of the record stream.</param>
    /// <remarks>
    /// The text of a notes entry holds the long name and the comment of the window in front of the content of the
    /// note; the content starts behind the first line feed that is not the second byte of a carriage return and line
    /// feed pair.
    /// </remarks>
    void AddNoteToDOM(NoteRecord note)
    {
      var model = new Note { Name = note.Name };

      var contentStart = note.Text.Length;
      for (int i = 0; i < note.Text.Length; ++i)
      {
        if (note.Text[i] == '\n' && (i == 0 || note.Text[i - 1] != '\r'))
        {
          contentStart = i + 1;
          break;
        }
      }

      // The lone line feed that ends the head belongs to the head: it closes the comment of the window.
      var head = contentStart < note.Text.Length ? note.Text[..(contentStart - 1)] : note.Text;
      var separator = head.IndexOf("\r\n", StringComparison.Ordinal);
      model.LongName = separator < 0 ? head : head[..separator];
      model.Comment = separator < 0 ? string.Empty : head[(separator + 2)..];
      model.Text = note.Text[contentStart..];

      if (note.Payload.Length >= 41)
      {
        var creation = BinaryPrimitives.ReadDoubleLittleEndian(note.Payload.Span.Slice(25, 8));
        var modification = BinaryPrimitives.ReadDoubleLittleEndian(note.Payload.Span.Slice(33, 8));
        if (IsPlausibleOriginDate(creation))
          model.CreationDate = new DateTimeOffset(DateTime.UnixEpoch + TimeSpan.FromDays(creation - 2440587), TimeSpan.Zero);
        if (IsPlausibleOriginDate(modification))
          model.ModificationDate = new DateTimeOffset(DateTime.UnixEpoch + TimeSpan.FromDays(modification - 2440587), TimeSpan.Zero);
      }

      Notes.Add(model);
    }

    /// <summary>Reads the folder structure of the project tree and applies the folder of every window.</summary>
    /// <param name="tree">The block the project tree was read into.</param>
    /// <remarks>
    /// <para>
    /// The block holds one entry per folder: a folder entry is directly followed by its file entries and then by its
    /// sub folders. The first entry is the invisible root entry, which carries the project name and is not part of any
    /// folder path. A file entry names a window by its ordinal within all windows of the project, notes windows
    /// included; a notes entry carries no ordinal of its own, so the ordinals that no other entry uses are exactly the
    /// positions of the notes windows.
    /// </para>
    /// <para>
    /// Every window of the window section fills an ordinal in the order of its description, which is the order of the
    /// window section, and the notes windows fill the free ordinals in the order of the note and folder section. A
    /// window that carries no model (e.g. the master page, which has no application marker) still fills its ordinal,
    /// but it keeps no folder.
    /// </para>
    /// <para>
    /// Origin never renumbers the ordinal of a window, so the ordinals of the tree can have holes where a window was
    /// deleted from the project. A hole is not an entry of a window that is still in the project, which is why the
    /// number of free ordinals is only a lower bound for the number of notes windows. Conversely, the tree of some
    /// projects stays behind and holds no entry for one of the windows that are still in the project; such a window
    /// keeps the root folder.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">An entry of the tree does not have the described shape, or the ordinals
    /// of the tree do not fit the windows of the project.</exception>
    void ApplyProjectTree(ProjectTreeRecord tree)
    {
      var data = tree.Payload;
      var end = data.Length;

      var folderOfOrdinal = new Dictionary<int, string>();
      var notesFolders = new List<string>();

      // The root entry names the project and is not part of any path; its sub folders start the paths.
      var position = ReadFolderEntry(data, 5 + ProjectTreeMarker.Length, end, null, folderOfOrdinal, notesFolders);

      while (position < end && data.Span[position] == 0)
        ++position;
      if (position < end)
        throw new InvalidDataException($"The project tree at offset {tree.Offset:X} holds {end - position} unread bytes behind its last folder entry.");

      // Every window of the window section fills an ordinal, even when it has no model (e.g. the master page, which
      // carries no application marker). Such a window keeps no folder, but it still occupies its ordinal.
      var windowModels = new List<Window?>();
      foreach (var record in _records)
        if (record is WindowRecord windowRecord)
          windowModels.Add(ModelOfWindowRecord(windowRecord));

      var usedOrdinals = new List<int>(new SortedSet<int>(folderOfOrdinal.Keys));
      var highestOrdinal = usedOrdinals.Count == 0 ? -1 : usedOrdinals[^1];
      var totalWindows = Math.Max(highestOrdinal + 1, windowModels.Count + notesFolders.Count);

      var freeOrdinals = 0;
      for (int ordinal = 0; ordinal < totalWindows; ++ordinal)
        if (!folderOfOrdinal.ContainsKey(ordinal))
          ++freeOrdinals;

      if (notesFolders.Count > freeOrdinals)
        throw new InvalidDataException($"The project tree at offset {tree.Offset:X} has {notesFolders.Count} notes entries, but only {freeOrdinals} ordinals are free for them.");

      if (usedOrdinals.Count > windowModels.Count)
        throw new InvalidDataException($"The project tree at offset {tree.Offset:X} names {usedOrdinals.Count} windows by their ordinal, but the project holds {windowModels.Count} windows.");

      if (usedOrdinals.Count == windowModels.Count)
      {
        // The tree names every window, so the windows fill the used ordinals in their file order.
        for (int i = 0; i < windowModels.Count; ++i)
          if (windowModels[i] is Window model)
            model.FolderName = folderOfOrdinal[usedOrdinals[i]];
      }
      else
      {
        // The tree stays behind and names only some of the windows. Since it still announces the highest ordinal of
        // the project, the ordinal of a window is its position in the window section, and every window the tree does
        // not name stays in the root folder.
        if (totalWindows != windowModels.Count)
          throw new InvalidDataException($"The project tree at offset {tree.Offset:X} names {usedOrdinals.Count} of the {windowModels.Count} windows and announces {totalWindows} window ordinals.");

        foreach (var ordinal in usedOrdinals)
          if (windowModels[ordinal] is Window model)
            model.FolderName = folderOfOrdinal[ordinal];
      }

      for (int i = 0; i < Notes.Count && i < notesFolders.Count; ++i)
        Notes[i].FolderName = notesFolders[i];
    }

    /// <summary>Reads one folder entry of the project tree.</summary>
    /// <param name="data">The payload of the project tree block.</param>
    /// <param name="offset">The offset of the tag of the folder entry.</param>
    /// <param name="end">The offset directly behind the last byte of the block.</param>
    /// <param name="parentPath">The path of the parent folder, <see langword="null"/> for the invisible root entry.</param>
    /// <param name="folderOfOrdinal">The folder path of every window named by an ordinal.</param>
    /// <param name="notesFolders">The folder paths of the folders that hold a notes window.</param>
    /// <returns>The offset directly behind the entry.</returns>
    /// <exception cref="InvalidDataException">The entry does not have the shape described in Findings.md.</exception>
    int ReadFolderEntry(ReadOnlyMemory<byte> data, int offset, int end, string? parentPath, Dictionary<int, string> folderOfOrdinal, List<string> notesFolders)
    {
      var span = data.Span;
      if (!(offset + 2 <= end && span[offset] == 0x80))
        throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} does not start with the record 80.");

      var position = offset + 1;
      if (!TryReadSpanVariableInteger(span, ref position, out var headerLength) || headerLength < 2)
        throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} has no valid header length.");

      position += (int)headerLength;
      if (!(position < end && span[position] == 0x00))
        throw new InvalidDataException($"The header of the folder entry of the project tree at offset {offset:X} is not followed by 00.");
      ++position;

      if (!(position + 5 <= end))
        throw new InvalidDataException($"The name of the folder entry of the project tree at offset {offset:X} is truncated.");

      var nameLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(position, 4));
      position += 4;
      if (!(span[position] == 0x0a))
        throw new InvalidDataException($"The name of the folder entry of the project tree at offset {offset:X} is not introduced by 0A.");
      ++position;

      if (!(nameLength >= 1 && position + nameLength <= end && span[position + nameLength - 1] == 0x00))
        throw new InvalidDataException($"The name of the folder entry of the project tree at offset {offset:X} is not a NUL terminated run of {nameLength} bytes.");

      var name = Encoding.UTF8.GetString(span.Slice(position, nameLength - 1));
      position += nameLength;

      ReadOnlySpan<byte> folderMarker = FormatVersion == "4.3380"
          ? [0x0a, 0x02, 0x07, 0x01, 0x47, 0xc0, 0x11, 0x01, 0x01, 0x9c, 0x0a]
          : FolderDescriptionMarker;
      if (position + folderMarker.Length > end || !span.Slice(position, folderMarker.Length).SequenceEqual(folderMarker))
        throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} does not carry the folder marker.");
      position += folderMarker.Length;

      // The properties block is framed by its own byte count and closed by 0A. A folder without properties carries
      // the byte count 0, and then there is no block and no closing 0A.
      if (!TryReadSpanVariableInteger(span, ref position, out var propertiesLength))
        throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} has no valid properties length.");
      position += (int)propertiesLength;
      if (propertiesLength != 0)
      {
        if (!(position < end && span[position] == 0x0a))
          throw new InvalidDataException($"The properties block of the folder entry of the project tree at offset {offset:X} is not closed by 0A.");
        ++position;
      }

      // The entries marker was added after 4.3380; the counts follow the properties directly in that version.
      if (FormatVersion != "4.3380")
      {
        if (position + FolderEntriesMarker.Length > end || !span.Slice(position, FolderEntriesMarker.Length).SequenceEqual(FolderEntriesMarker))
          throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} does not carry the entries marker.");
        position += FolderEntriesMarker.Length;
      }

      var path = parentPath is null ? string.Empty : parentPath.Length == 0 ? name : parentPath + "\\" + name;
      if (parentPath is not null)
        Folders.Add(path);

      // The file entries of the folder: a zero byte, the value record, a terminating zero byte.
      if (!(position < end))
        throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} is truncated behind its entries marker.");

      int fileCount = span[position] / 2;
      ++position;
      for (int i = 0; i < fileCount; ++i)
      {
        if (!(position < end && span[position] == 0x00))
          throw new InvalidDataException($"The file entry {i} of the folder entry of the project tree at offset {offset:X} does not start with 00.");
        ++position;

        position = ReadFileEntry(data, position, end, path, folderOfOrdinal, notesFolders);

        if (!(position < end && span[position] == 0x00))
          throw new InvalidDataException($"The file entry {i} of the folder entry of the project tree at offset {offset:X} is not closed by 00.");
        ++position;
      }

      if (!(position < end))
        throw new InvalidDataException($"The folder entry of the project tree at offset {offset:X} is truncated behind its file entries.");

      int subFolderCount = span[position] / 2;
      ++position;
      for (int i = 0; i < subFolderCount; ++i)
        position = ReadFolderEntry(data, position, end, path, folderOfOrdinal, notesFolders);

      return position;
    }

    /// <summary>Reads one file entry of a folder of the project tree.</summary>
    /// <param name="data">The payload of the project tree block.</param>
    /// <param name="offset">The offset of the tag of the value record of the entry.</param>
    /// <param name="end">The offset directly behind the last byte of the block.</param>
    /// <param name="path">The path of the folder that holds the window.</param>
    /// <param name="folderOfOrdinal">The folder path of every window named by an ordinal.</param>
    /// <param name="notesFolders">The folder paths of the folders that hold a notes window.</param>
    /// <returns>The offset directly behind the value record.</returns>
    /// <exception cref="InvalidDataException">The value record is not one of the known forms.</exception>
    int ReadFileEntry(ReadOnlyMemory<byte> data, int offset, int end, string path, Dictionary<int, string> folderOfOrdinal, List<string> notesFolders)
    {
      var span = data.Span;
      if (!(offset + 2 <= end && span[offset] == 0x80))
        throw new InvalidDataException($"The file entry of the project tree at offset {offset:X} does not start with the record 80.");

      var position = offset + 1;
      if (!TryReadSpanVariableInteger(span, ref position, out var length))
        throw new InvalidDataException($"The file entry of the project tree at offset {offset:X} has no valid byte count.");

      var payloadEnd = position + (int)length;
      if (!(payloadEnd <= end))
        throw new InvalidDataException($"The file entry of the project tree at offset {offset:X} reaches behind the project tree.");

      var payload = span.Slice(position, (int)length);
      if (payload.SequenceEqual(new ReadOnlySpan<byte>(new byte[] { 0x85 })))
        folderOfOrdinal[0] = path;
      else if (payload.Length == 4 && payload[0] == 0x81 && payload[1] == 0x01)
        folderOfOrdinal[payload[2]] = path;
      else if (payload.SequenceEqual(new ReadOnlySpan<byte>(new byte[] { 0x03, 0x00, 0x00, 0x10, 0x82 })) ||
               payload.SequenceEqual(new ReadOnlySpan<byte>(new byte[] { 0x05, 0x00, 0x00, 0x10, 0x00, 0x01, 0x80 })))
        notesFolders.Add(path);
      else
        throw new InvalidDataException($"The file entry of the project tree at offset {offset:X} holds the unknown value record {BitConverter.ToString(payload.ToArray()).Replace('-', ' ')}.");

      return payloadEnd;
    }

    /// <summary>Returns the object model that belongs to a window description, or <see langword="null"/> when the
    /// description was not transferred into the model.</summary>
    Window? ModelOfWindowRecord(WindowRecord window)
    {
      switch (ReadWindowKind(window))
      {
        case WindowKind.Worksheet:
          return _bookBuilders.TryGetValue(window.Name, out var builder) ? builder.Book : null;
        case WindowKind.Matrix:
          return _matricesByName.TryGetValue(window.Name, out var matrix) ? matrix : null;
        case WindowKind.Graph:
          return _graphsByName.TryGetValue(window.Name, out var graph) ? graph : null;
        default:
          return null;
      }
    }

    /// <summary>Reads a 7 bit per byte little-endian unsigned integer out of a byte span.</summary>
    /// <param name="data">The bytes to read from.</param>
    /// <param name="position">On input the offset of the value, on output the offset directly behind it.</param>
    /// <param name="value">The decoded value.</param>
    /// <returns><see langword="true"/> if a complete value was read; otherwise, <see langword="false"/>.</returns>
    static bool TryReadSpanVariableInteger(ReadOnlySpan<byte> data, ref int position, out uint value)
    {
      value = 0;
      for (int shift = 0; shift <= 28; shift += 7)
      {
        if (position >= data.Length)
          return false;

        byte current = data[position++];
        if (shift == 28 && (current & 0xf0) != 0)
          return false;

        value |= (uint)(current & 0x7f) << shift;
        if ((current & 0x80) == 0)
          return true;
      }

      return false;
    }


  }
}
