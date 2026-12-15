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
using System.Globalization;
using System.IO;
using System.Linq;

namespace Altaxo.Serialization.Origin.Opju
{
  public partial class OriginOpjuParser
  {
    /// <summary>The books in the order the first dataset of a book occurs in the file.</summary>
    private List<Book> _books = [];

    /// <summary>Maps a book name to the sheets of that book that are being filled while its datasets are read.</summary>
    private Dictionary<string, BookBuilder> _bookBuilders = new(StringComparer.Ordinal);

    /// <summary>Dataset columns whose worksheet ownership is not confirmed by a window sheet description.</summary>
    internal List<SpreadColumn> UnresolvedDatasets { get; } = [];

    /// <summary>Maps a matrix name to the matrix that was created for it.</summary>
    private Dictionary<string, Matrix> _matricesByName = new(StringComparer.Ordinal);

    /// <summary>Maps a graph name to the graph that was created for it.</summary>
    private Dictionary<string, Graph> _graphsByName = new(StringComparer.Ordinal);

    /// <summary>Gets the books resolved from the worksheet dataset names, in the order the datasets occur in the file.</summary>
    public IReadOnlyList<Book> Books => _books;

    /// <summary>
    /// Gets the matrices.
    /// </summary>
    public List<Matrix> Matrices { get; set; } = [];

    /// <summary>
    /// Gets the graphs.
    /// </summary>
    public List<Graph> Graphs { get; set; } = [];

    /// <summary>
    /// Gets the notes.
    /// </summary>
    public List<Note> Notes { get; set; } = [];

    /// <summary>
    /// Gets the folders declared in the Origin project.
    /// </summary>
    /// <remarks>
    /// A folder is given by its full path with the sub folders separated by a backslash. The folders are listed in
    /// the order of the project tree, a sub folder directly behind its parent. The invisible root folder of the
    /// tree is not listed.
    /// </remarks>
    public List<string> Folders { get; set; } = [];

    /// <summary>Adds the window a description describes to the DOM, or refines the object that the datasets of the window already created.</summary>
    /// <param name="windowRecord">The description of the window.</param>
    /// <returns>The DOM object of the window, or <see langword="null"/> when the description does not describe a
    /// window that is transferred into the object model.</returns>
    /// <remarks>
    /// <para>
    /// Which kind of window a description describes follows from the child record that names the application which
    /// wrote the project: every one of the 257 descriptions of the fixture corpus holds exactly one child whose payload
    /// ends with the text <c>ORIGIN</c>. That child is <c>83 0D 05 00 04 00 02 11 11 ORIGIN</c> for a worksheet - 240
    /// times - <c>83 0D 04 00 03 00 02 11 11 ORIGIN</c> for a matrix - 15 times - and <c>81 06 ORIGIN</c> for a graph -
    /// 2 times. The 15 matrix markers belong to the 15 windows whose names are the names of the matrix datasets, and
    /// the 240 worksheet markers belong to the 227 windows that hold datasets and the 13 windows of worksheets without
    /// any column.
    /// </para>
    /// <para>
    /// The data column section is read before the window section, so the book or the matrix of a window usually exists
    /// already and only the metadata of the window is added to it. A worksheet window without datasets adds an empty
    /// book, and a graph window adds a <see cref="Graph"/>, which no dataset announces. A notes window carries no name
    /// field in its description and is therefore never a <see cref="WindowRecord"/>; it is read by the note and folder
    /// section.
    /// </para>
    /// <para>
    /// The long name and the comment of a window are not refined here, because they do not stand inside the
    /// description: the block that holds them begins at the first byte behind the description, see the section about
    /// the long name of a window in Findings.md.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The description holds the application marker more than once,
    /// the marker does not have one of the known shapes, or the dates of the window do not have the described shape.</exception>
    public Window? ParseWindowRecordToDOM(WindowRecord windowRecord)
    {
      var kind = ReadWindowKind(windowRecord);

      // A window whose kind stays unresolved, such as the master page of a layout, is not transferred into the
      // object model; only its description record is kept.
      if (kind == WindowKind.Other)
        return null;

      Window window;
      switch (kind)
      {
        case WindowKind.Graph:
          if (!_graphsByName.TryGetValue(windowRecord.Name, out var graph))
          {
            graph = new Graph { Name = windowRecord.Name };
            _graphsByName.Add(windowRecord.Name, graph);
            Graphs.Add(graph);
          }

          window = graph;
          break;

        case WindowKind.Matrix:
          // The matrix of a matrix window is usually there because its dataset was read earlier; only a matrix
          // without any dataset has to be created here.
          if (!_matricesByName.TryGetValue(windowRecord.Name, out var matrix))
          {
            matrix = new Matrix { Name = windowRecord.Name };
            _matricesByName.Add(windowRecord.Name, matrix);
            Matrices.Add(matrix);
          }

          window = matrix;
          break;

        default:
          window = GetOrCreateBookBuilder(windowRecord.Name).Book;
          break;
      }

      window.Name = windowRecord.Name;
      window.DescriptionRecord = windowRecord;
      ReadWindowDates(windowRecord, window);

      return window;
    }

    /// <summary>Returns the kind of window that the description describes, taken from its marker.</summary>
    /// <remarks>
    /// <para>
    /// A worksheet and a matrix name the application that wrote the project; the four bytes in front of the marker
    /// tell the two kinds apart. A graph has no such marker: it names the graph template the window was created from
    /// instead, either as a plain name or behind the identifier of the template.
    /// </para>
    /// <para>
    /// External projects use the spelling <c>Origin</c>, additional template names, and additional prefixes in front
    /// of the marker - for example the installation path of the application. When the prefix does not name the kind,
    /// the kind is taken from what the data column section announced: only a window whose name is the name of an
    /// already known matrix is a matrix, every other window with an application marker holds the columns of a book.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The description holds the application marker more than once.</exception>
    WindowKind ReadWindowKind(WindowRecord window)
    {
      TLVRecord? applicationMarker = null;
      TLVRecord? templateMarker = null;

      foreach (var child in window.Children.OfType<TLVRecord>())
      {
        if (IsApplicationMarker(child))
        {
          if (applicationMarker is not null)
            throw new InvalidDataException($"The window description at offset {window.Offset:X} holds the application marker more than once.");

          applicationMarker = child;
        }
        else if (templateMarker is null && IsGraphTemplateMarker(child))
        {
          templateMarker = child;
        }
      }

      if (applicationMarker is null)
      {
        // A window description without any marker describes a window that is not transferred into the object model,
        // for example the master page of a layout; its kind stays unresolved.
        if (templateMarker is null)
          return WindowKind.Other;

        return WindowKind.Graph;
      }

      var payload = applicationMarker.Payload.Span;

      if (payload[..4].SequenceEqual(WorksheetApplicationPrefix))
        return WindowKind.Worksheet;

      if (payload[..4].SequenceEqual(MatrixApplicationPrefix))
        return _bookBuilders.ContainsKey(window.Name) && !_matricesByName.ContainsKey(window.Name)
            ? WindowKind.Worksheet : WindowKind.Matrix;

      return _matricesByName.ContainsKey(window.Name) ? WindowKind.Matrix : WindowKind.Worksheet;
    }

    /// <summary>Reads the creation date and - when the description carries one - the modification date of the window.</summary>
    /// <remarks>
    /// The dates are the only timestamps of the window that stand inside its description. They are held by the child
    /// with tag <c>0x86</c>, which announces the creation date and, in 253 of the 257 descriptions, the modification
    /// date as well; the graphs of the corpus hold them in a child with tag <c>0x85</c> behind a one byte prefix. An
    /// additional graph form uses tag <c>0x84</c> with the two-byte prefix <c>01 80</c>. Some descriptions use a
    /// repeated-byte prefix for the first three date bytes, framed by <see cref="ParentRecord.ReadParts"/>.
    /// Some worksheet and graph descriptions have an immediately following tag-85 settings payload of length 13 or 8,
    /// not a second date; see <see cref="IsSettingsPayloadBehindDates"/>.
    /// </remarks>
    /// <exception cref="InvalidDataException">The description holds the dates more than once, or the dates record has
    /// a length that does not fit the described shapes.</exception>
    static void ReadWindowDates(WindowRecord window, Window domWindow)
    {
      TLVRecord? dates = null;
      foreach (var child in window.Children.OfType<TLVRecord>())
      {
        bool isGraphDateRecord = IsGraphWindowDatesRecord(child);
        if ((child.Tag is not (0x86 or 0x85) && !isGraphDateRecord) || child.Payload.Length < 8)
          continue;

        // The extended marker of a graph template shares the tag of the dates of a graph.
        if (!isGraphDateRecord && IsGraphTemplateMarker(child))
          continue;

        // The settings payload that some worksheets and graphs store directly behind their timestamps shares the tag.
        if (dates is not null && dates.NextOffset == child.Offset && IsSettingsPayloadBehindDates(child))
          continue;

        if (dates is not null)
          throw new InvalidDataException($"The window description at offset {window.Offset:X} holds the dates of the window more than once.");

        dates = child;
      }

      if (dates is null)
        return;

      var payload = dates is RepeatedPrefixDatesRecord compactDates ? compactDates.DecodeDates().AsSpan() : dates.Payload.Span;
      int offset;
      if (dates.Tag == 0x86 && (payload.Length == 8 || payload.Length == 0x10))
        offset = 0;
      else if (dates.Tag == 0x85 && (payload.Length == 0x11 || payload.Length == 9))
        offset = 1;
      else if (IsGraphWindowDatesRecord(dates))
        offset = 2;
      else
        throw new InvalidDataException($"The dates record at offset {dates.Offset:X} of the window description at offset {window.Offset:X} has the unexpected length {payload.Length:X2}.");

      domWindow.CreationDate = ReadOriginDate(payload[offset..], dates);

      if (payload.Length - offset >= 16)
        domWindow.ModificationDate = ReadOriginDate(payload[(offset + 8)..], dates);
    }

    /// <summary>Recognizes the graph date child with its observed two-byte prefix and two timestamp values.</summary>
    static bool IsGraphWindowDatesRecord(TLVRecord child)
    {
      var payload = child.Payload.Span;
      return child.Tag == 0x84 && payload.Length == 0x12 && payload[0] == 0x01 && payload[1] == 0x80;
    }

    /// <summary>Determines whether a child is the settings payload observed directly behind a dates record.</summary>
    /// <remarks>
    /// Every such payload opens with two identical little-endian values, which name no date, so a payload with this
    /// prefix is never a dates record. The value itself differs from window to window (<c>0x0258</c> in most
    /// descriptions, <c>0x04B0</c> in others). The thirteen byte shape closes with <c>00 00</c> behind which stands
    /// either <c>11</c> or <c>FC</c>; the six bytes in between hold three little-endian values that differ from
    /// window to window. The eight byte shape holds two further little-endian values behind the prefix. All
    /// occurrences of these shapes in the corpus stand directly behind a dates record, and no dates record has this
    /// shape: a dates record with tag <c>0x85</c> is always nine or seventeen bytes long.
    /// </remarks>
    static bool IsSettingsPayloadBehindDates(TLVRecord child)
    {
      var payload = child.Payload.Span;
      if (child.Tag != 0x85 || payload.Length < 8)
        return false;

      // The settings payload opens with two identical little-endian values, which name no date.
      if (payload[0] != payload[2] || payload[1] != payload[3])
        return false;

      // The thirteen byte shape closes with 00 00 behind which stands 11 or FC.
      if (payload.Length == 13)
        return payload[10] == 0x00 && payload[11] == 0x00 && payload[12] is 0x11 or 0xFC;

      // The eight byte shape holds two further little-endian values behind the prefix.
      return payload.Length == 8;
    }

    /// <summary>Converts the eight bytes of a little-endian Origin date value to a timestamp.</summary>
    /// <remarks>
    /// <para>
    /// An Origin date value counts the days since the unix epoch in the Julian numbering that Origin uses for the
    /// values of date columns as well: <c>2440587</c> is the value of the unix epoch and an integer value names
    /// midnight, i.e. the value is half a day below the astronomical Julian day number. The fraction of the day is
    /// therefore the time of day, so not only whole minutes but the seconds and their fractions are stored too. The
    /// <c>CreationDate</c> fixtures show this: the window <c>Book1</c> of <c>OneBookOneSheetTwoColumns.opju</c> holds
    /// <c>2461381.7298495369</c>, which names 17:30:59, while the application shows 17:30 for it. Most window dates are
    /// stored to the whole second, and a double of this magnitude determines a value only to about tens of microseconds,
    /// so the sub-second digits within that noise are not meaningful and are not rounded away.
    /// </para>
    /// <para>
    /// The value names no time zone: it is the calendar time as the application displays it, i.e. the local time of
    /// the machine that wrote the project. The timestamp is therefore reported with the zero offset, which keeps the
    /// displayed calendar time intact.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The value is not the date value of a plausible date.</exception>
    static DateTimeOffset ReadOriginDate(ReadOnlySpan<byte> payload, TLVRecord record)
    {
      var days = BinaryPrimitives.ReadDoubleLittleEndian(payload);

      if (!IsPlausibleOriginDate(days))
        throw new InvalidDataException($"The record at offset {record.Offset:X} holds {days}, which is not the date value of a plausible date.");

      return new DateTimeOffset(DateTime.UnixEpoch + TimeSpan.FromDays(days - 2440587), TimeSpan.Zero);
    }

    /// <summary>Tells whether a value is the Origin date value of a plausible date.</summary>
    /// <param name="days">The candidate value.</param>
    /// <returns><see langword="true"/> when the value names a date between 1858 and 2406.</returns>
    /// <remarks>The range covers every date a project can name: the oldest creation date of the corpus stands far
    /// above its lower bound, while values outside the range are the noise of bytes that name no date at all.</remarks>
    static bool IsPlausibleOriginDate(double days) => double.IsFinite(days) && days >= 2400000 && days <= 2600000;

    /// <summary>Tells whether the bytes hold one or two plausible little-endian Origin date values.</summary>
    /// <param name="data">The complete project bytes.</param>
    /// <param name="offset">The offset of the first value.</param>
    /// <param name="length">The number of bytes to examine, which has to be a multiple of eight.</param>
    /// <returns><see langword="true"/> when every value of the run is the value of a plausible date.</returns>
    static bool HoldsPlausibleOriginDates(byte[] data, int offset, int length)
    {
      if (length < 8 || length % 8 != 0)
        return false;

      for (int i = 0; i < length; i += 8)
        if (!IsPlausibleOriginDate(BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset + i, 8))))
          return false;

      return true;
    }

    /// <summary>Tells whether the child names the application that wrote the project.</summary>
    /// <remarks>
    /// The marker is the three byte sequence <c>02 11 11</c> behind a short prefix, followed by the name of the
    /// application or - in projects of other writers - by the installation path of the application. The four bytes
    /// that begin the payload of the marker tell a worksheet from a matrix, see <see cref="WorksheetApplicationPrefix"/>.
    /// </remarks>
    static bool IsApplicationMarker(TLVRecord record)
    {
      if (record.Tag is not (0x82 or 0x83))
        return false;

      var payload = record.Payload.Span;
      for (int i = 4; i <= 7 && i + ApplicationMarker.Length < payload.Length; ++i)
      {
        if (payload.Slice(i, ApplicationMarker.Length).SequenceEqual(ApplicationMarker))
          return true;
      }

      return false;
    }

    /// <summary>Recognizes the graph template markers observed in window descriptions.</summary>
    /// <remarks>
    /// <para>
    /// The plain form of the marker is only the name of the template, sometimes followed by the settings of the
    /// template. The settings are separated from the name by a zero byte, and the name has no fixed length: the corpus
    /// holds names of four, eight and nine characters. This form is only used by the children with tag <c>0x80</c>
    /// and <c>0x81</c>; behind any other tag a short printable payload names something else, so it is not classified.
    /// </para>
    /// <para>
    /// The extended form holds the name behind the two byte marker <c>17 17</c> or <c>17 00</c>, and occurs behind the
    /// tags <c>0x80</c>, <c>0x82</c> and <c>0x85</c>. The identifier of the template is repeated in another child of
    /// the description, and the settings of the template can stand behind the name or - in one observed description -
    /// in front of it.
    /// </para>
    /// </remarks>
    static bool IsGraphTemplateMarker(TLVRecord record)
    {
      if (record.Tag is not (0x80 or 0x81 or 0x82 or 0x84 or 0x85))
        return false;

      var payload = record.Payload.Span;
      if (record.Tag is 0x80 or 0x81 && (IsTemplateName(payload) || IsNameClosedBySettings(payload)))
        return true;

      for (int i = 2; i + 4 <= payload.Length; ++i)
      {
        if (payload[i] != 0x17 || (payload[i + 1] != 0x17 && payload[i + 1] != 0x00))
          continue;

        var name = payload[(i + 2)..];
        int end = 0;
        while (end < name.Length && IsTemplateNameByte(name[end]))
          ++end;

        // The name either ends the payload or is closed by a zero byte, behind which the settings stand.
        if (end >= 2 && (end == name.Length || name[end] == 0))
          return true;
      }

      return false;
    }

    /// <summary>Tells whether the payload is the name of a template followed by a zero byte and the settings.</summary>
    static bool IsNameClosedBySettings(ReadOnlySpan<byte> payload)
    {
      int end = 0;
      while (end < payload.Length && IsTemplateNameByte(payload[end]))
        ++end;

      return end >= 2 && end + 1 < payload.Length && payload[end] == 0;
    }

    /// <summary>Tells whether the payload is only the name of a graph template or of the application.</summary>
    static bool IsTemplateName(ReadOnlySpan<byte> payload)
    {
      if (payload.Length < 2)
        return false;

      for (int i = 0; i < payload.Length; ++i)
        if (!IsTemplateNameByte(payload[i]))
          return false;

      return true;
    }

    /// <summary>Tells whether the byte is a character used in the observed template names.</summary>
    static bool IsTemplateNameByte(byte b) =>
        b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'_' or (byte)'-';

    /// <summary>The sequence that introduces the name of the application in the application marker.</summary>
    static ReadOnlySpan<byte> ApplicationMarker => [0x02, 0x11, 0x11];

    /// <summary>The four bytes in front of the application marker of a worksheet.</summary>
    static ReadOnlySpan<byte> WorksheetApplicationPrefix => [0x05, 0x00, 0x04, 0x00];

    /// <summary>The four bytes in front of the application marker of a matrix.</summary>
    static ReadOnlySpan<byte> MatrixApplicationPrefix => [0x04, 0x00, 0x03, 0x00];

    /// <summary>The uppercase application name observed in the fixture corpus.</summary>
    static ReadOnlySpan<byte> ApplicationName => "ORIGIN"u8;

    /// <summary>The kind of window that a window description describes.</summary>
    enum WindowKind
    {
      /// <summary>A worksheet window, which holds the columns of a book.</summary>
      Worksheet,

      /// <summary>A matrix window, which holds the sheets of a matrix.</summary>
      Matrix,

      /// <summary>A graph window.</summary>
      Graph,

      /// <summary>A window whose kind stays unresolved, such as the master page of a layout.</summary>
      Other
    }

    /// <summary>Inserts one dataset of the data column section into the DOM.</summary>
    /// <param name="declaringRecord">The parent record that describes the dataset.</param>
    /// <param name="valueBlockRecord">The value block that holds the items of the dataset.</param>
    /// <param name="stringPool">The string pool used for text-backed numeric values.</param>
    /// <remarks>
    /// <para>
    /// Whether a dataset holds a worksheet column or the cells of a matrix sheet is announced by the record behind
    /// the dataset name: <c>C8/CA/CB/E8 10</c> and <c>CA/CB 11</c> describe worksheet columns. The known matrix
    /// descriptors have a second byte of <c>50</c> or <c>51</c>, but <c>C8/C9 50</c> can also occur on worksheet columns
    /// whose names follow the worksheet naming convention.
    /// </para>
    /// <para>
    /// The window and the sheet a dataset belongs to come from its name: a worksheet dataset is named <c>Book1_A</c>
    /// for sheet 1 and <c>Book1_A@2</c> for sheet 2, a matrix dataset is named after its matrix, e.g. <c>MBook1</c>.
    /// The names of the sheets themselves are not stored in the dataset, so a sheet is identified by its number only,
    /// and a sheet number that no dataset of the book uses yields an empty sheet.
    /// </para>
    /// <para>
    /// The value block is kept as it is encoded; decoding its items into cell values is a separate pass. A member of
    /// the column that the dataset does not determine, such as the plot role or the display format of the column,
    /// keeps the value documented on <see cref="SpreadColumn"/>.
    /// </para>
    /// </remarks>
    public void ParseDataSetToDOM(ParentRecord declaringRecord, ValueBlockRecord valueBlockRecord, ReadOnlyMemory<byte> stringPool)
    {
      var description = ReadDatasetDescription(declaringRecord);

      // The values of a plot dataset stay in the record list, but they do not extend the columns of the sheet: the
      // sheet description counts only the columns that are designated in the window of the book.
      if (description.IsPlotDataset)
        return;

      var column = CreateSpreadColumn(description, declaringRecord, valueBlockRecord, stringPool);

      if (description.IsMatrix)
      {
        if (!_matricesByName.TryGetValue(description.WindowName, out var matrix))
        {
          matrix = new Matrix { Name = description.WindowName };
          _matricesByName.Add(description.WindowName, matrix);
          Matrices.Add(matrix);
        }

        // The datasets of a matrix are its sheets: the dataset of the matrix itself is sheet 1, and a name with
        // an at sign announces another sheet number.
        while (matrix.Sheets.Count < description.SheetNumber)
          matrix.Sheets.Add(new MatrixSheet(string.Empty, matrix.Sheets.Count));

        column.Sheet = description.SheetNumber - 1;
        matrix.Datasets.Add(column);
      }
      else
      {
        var builder = GetOrCreateBookBuilder(description.WindowName);
        var sheetPosition = builder.GetOrCreateSheetPosition(description.SheetNumber);
        var sheet = builder.Sheets[sheetPosition];

        // Column names are unique within a sheet, so a dataset that announces a column name the sheet already
        // holds is a stray duplicate and does not extend the sheet. This keeps a dataset without an at-sign
        // suffix that sits in the region of another sheet from adding a second column of the same name.
        if (sheet.Columns.Any(c => string.Equals(c.Name, column.Name, StringComparison.Ordinal)))
          return;

        column.Index = sheet.Columns.Count;
        column.ColIndex = column.Index + 1;

        // The sheet number the dataset name announces is one-based, the sheet index of a column is zero-based.
        column.Sheet = description.SheetNumber - 1;

        // A sheet record is immutable, so the sheet of the book is replaced by the sheet that holds the new column.
        builder.Sheets[sheetPosition] = sheet with { Columns = [.. sheet.Columns, column] };
      }
    }

    /// <summary>Creates the column of a dataset from its description and its value block.</summary>
    static SpreadColumn CreateSpreadColumn(DatasetDescription description, ParentRecord declaringRecord, ValueBlockRecord valueBlockRecord, ReadOnlyMemory<byte> stringPool)
    {
      // The populated-extent marker is established for worksheets, not matrix datasets.
      var blockToDecode = description.IsMatrix
          ? valueBlockRecord with { Item = valueBlockRecord.Item with { PopulatedExtent = -1 } }
          : valueBlockRecord;
      var column = new SpreadColumn(description.DatasetName, description.ElementWidth, [declaringRecord],
          valueBlockRecord, valueBlockRecord.Offset, valueBlockRecord.ItemCount, valueBlockRecord.Payload)
      {
        Name = description.ColumnName,
        LegacyDisplayName = description.LegacyDisplayName,
        NumRows = (int)valueBlockRecord.ItemCount,
        DeserializedDataType = MapDeserializedDataType(valueBlockRecord.Item.ItemType)
      };

      if (blockToDecode.Item.ItemType == ValueBlockItemType.Complex)
        (column.Data, column.ImaginaryData) = DecodeComplexValueBlock(blockToDecode);
      else
        column.Data = DecodeValueBlock(blockToDecode, stringPool);

      return column;
    }

    /// <summary>Maps the item type of a value block to the data type its values were read as.</summary>
    static DeserializedDataType MapDeserializedDataType(ValueBlockItemType itemType) =>
        itemType switch
        {
          ValueBlockItemType.Text => DeserializedDataType.Text,
          ValueBlockItemType.TextNumeric => DeserializedDataType.TextAndNumber,
          ValueBlockItemType.Single => DeserializedDataType.Single,
          ValueBlockItemType.Double => DeserializedDataType.Double,
          ValueBlockItemType.Complex => DeserializedDataType.Complex,
          ValueBlockItemType.Int32 => DeserializedDataType.Int32,
          ValueBlockItemType.UInt32 => DeserializedDataType.UInt32,
          ValueBlockItemType.Int16 => DeserializedDataType.Int16,
          ValueBlockItemType.UInt16 => DeserializedDataType.UInt16,
          ValueBlockItemType.SByte => DeserializedDataType.SByte,
          ValueBlockItemType.Byte => DeserializedDataType.Byte,
          _ => DeserializedDataType.Unknown
        };

    /// <summary>Returns the builder of the book with the given name, adding the book to the DOM when it is new.</summary>
    BookBuilder GetOrCreateBookBuilder(string bookName)
    {
      if (!_bookBuilders.TryGetValue(bookName, out var builder))
      {
        builder = new BookBuilder(bookName);
        _bookBuilders.Add(bookName, builder);
        _books.Add(builder.Book);
      }

      return builder;
    }

    /// <summary>Evaluates per-cell formulas that consist of two same-sheet cell references and one arithmetic operator.</summary>
    void ResolveWorksheetCellFormulas()
    {
      foreach (var book in _books)
      {
        foreach (var sheet in book.Sheets)
        {
          var columns = sheet.Columns.ToDictionary(column => column.Name, StringComparer.OrdinalIgnoreCase);
          int remainingPasses = columns.Count;
          bool changed;
          do
          {
            changed = false;
            foreach (var column in sheet.Columns)
            {
              for (int row = 0; row < column.Data.Count; ++row)
              {
                var cell = column.Data[row];
                if (!cell.IsString || !TryEvaluateCellFormula(cell.AsString(), columns, column, row, out var result))
                  continue;

                column.Data[row] = result;
                changed = true;
              }
            }
          } while (changed && --remainingPasses > 0);
        }
      }
    }

    static bool TryEvaluateCellFormula(string expression, IReadOnlyDictionary<string, SpreadColumn> columns,
        SpreadColumn formulaColumn, int formulaRow, out Variant result)
    {
      var activeCells = new HashSet<(SpreadColumn Column, int Row)> { (formulaColumn, formulaRow) };
      return TryEvaluateCellFormula(expression, columns, activeCells, out result);
    }

    static bool TryEvaluateCellFormula(string expression, IReadOnlyDictionary<string, SpreadColumn> columns,
        HashSet<(SpreadColumn Column, int Row)> activeCells, out Variant result)
    {
      result = default;
      if (expression.Length < 2 || expression[0] != '=')
        return false;

      int position = 1;
      if (!TryParseFormulaSum(expression, ref position, columns, activeCells, out var numericResult))
        return false;
      SkipFormulaWhitespace(expression, ref position);
      if (position != expression.Length)
        return false;

      if (numericResult.HasValue)
        result = new Variant(numericResult.Value);
      return true;
    }

    static bool TryParseFormulaSum(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      if (!TryParseFormulaProduct(expression, ref position, columns, activeCells, out value))
        return false;

      while (true)
      {
        SkipFormulaWhitespace(expression, ref position);
        if (position >= expression.Length || expression[position] is not ('+' or '-'))
          return true;

        char operation = expression[position++];
        if (!TryParseFormulaProduct(expression, ref position, columns, activeCells, out var right))
          return false;
        value = value.HasValue && right.HasValue
          ? operation == '+' ? value.Value + right.Value : value.Value - right.Value
          : null;
      }
    }

    static bool TryParseFormulaProduct(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      if (!TryParseFormulaUnary(expression, ref position, columns, activeCells, out value))
        return false;

      while (true)
      {
        SkipFormulaWhitespace(expression, ref position);
        if (position >= expression.Length || expression[position] is not ('*' or '/'))
          return true;

        char operation = expression[position++];
        if (!TryParseFormulaUnary(expression, ref position, columns, activeCells, out var right))
          return false;
        value = value.HasValue && right.HasValue
          ? operation == '*' ? value.Value * right.Value : value.Value / right.Value
          : null;
      }
    }

    static bool TryParseFormulaUnary(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      SkipFormulaWhitespace(expression, ref position);
      if (position < expression.Length && expression[position] is '+' or '-')
      {
        char sign = expression[position++];
        if (!TryParseFormulaUnary(expression, ref position, columns, activeCells, out value))
          return false;
        if (sign == '-' && value.HasValue)
          value = -value.Value;
        return true;
      }

      return TryParseFormulaPower(expression, ref position, columns, activeCells, out value);
    }

    static bool TryParseFormulaPower(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      if (!TryParseFormulaPrimary(expression, ref position, columns, activeCells, out value))
        return false;

      SkipFormulaWhitespace(expression, ref position);
      if (position < expression.Length && expression[position] == '^')
      {
        ++position;
        if (!TryParseFormulaUnary(expression, ref position, columns, activeCells, out var exponent))
          return false;
        value = value.HasValue && exponent.HasValue ? Math.Pow(value.Value, exponent.Value) : null;
      }
      return true;
    }

    static bool TryParseFormulaPrimary(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      SkipFormulaWhitespace(expression, ref position);
      value = null;
      if (position >= expression.Length)
        return false;

      if (expression[position] == '(')
      {
        ++position;
        if (!TryParseFormulaSum(expression, ref position, columns, activeCells, out value))
          return false;
        SkipFormulaWhitespace(expression, ref position);
        if (position >= expression.Length || expression[position++] != ')')
          return false;
        return true;
      }

      if (TryParseFormulaFunction(expression, ref position, columns, activeCells, out value) ||
          TryReadFormulaCellReference(expression, ref position, columns, activeCells, out value))
        return true;

      int start = position;
      bool hasDigit = false;
      while (position < expression.Length && expression[position] is >= '0' and <= '9')
      {
        hasDigit = true;
        ++position;
      }
      if (position < expression.Length && expression[position] == '.')
      {
        ++position;
        while (position < expression.Length && expression[position] is >= '0' and <= '9')
        {
          hasDigit = true;
          ++position;
        }
      }
      if (hasDigit && position < expression.Length && expression[position] is 'e' or 'E')
      {
        int exponentStart = ++position;
        if (position < expression.Length && expression[position] is '+' or '-')
          ++position;
        int exponentDigits = position;
        while (position < expression.Length && expression[position] is >= '0' and <= '9')
          ++position;
        if (position == exponentDigits)
          position = exponentStart - 1;
      }

      if (!hasDigit || !double.TryParse(expression.AsSpan(start, position - start), NumberStyles.Float,
          CultureInfo.InvariantCulture, out double number))
        return false;
      value = number;
      return true;
    }

    static bool TryParseFormulaFunction(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      value = null;
      int start = position;
      while (position < expression.Length && expression[position] is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
        ++position;
      if (position == start)
        return false;

      var functionName = expression[start..position];
      SkipFormulaWhitespace(expression, ref position);
      if (!string.Equals(functionName, "log", StringComparison.OrdinalIgnoreCase) ||
          position >= expression.Length || expression[position++] != '(')
      {
        position = start;
        return false;
      }

      if (!TryParseFormulaSum(expression, ref position, columns, activeCells, out var argument))
      {
        position = start;
        return false;
      }
      SkipFormulaWhitespace(expression, ref position);
      if (position >= expression.Length || expression[position++] != ')')
      {
        position = start;
        return false;
      }

      value = argument.HasValue ? Math.Log10(argument.Value) : null;
      return true;
    }

    static bool TryReadFormulaCellReference(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, HashSet<(SpreadColumn Column, int Row)> activeCells, out double? value)
    {
      value = null;
      int start = position;
      if (position < expression.Length && expression[position] == '$')
        ++position;
      int columnStart = position;
      while (position < expression.Length && expression[position] is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
        ++position;
      if (position == columnStart)
      {
        position = start;
        return false;
      }

      var columnName = expression[columnStart..position];
      if (position < expression.Length && expression[position] == '$')
        ++position;
      int rowStart = position;
      while (position < expression.Length && expression[position] is >= '0' and <= '9')
        ++position;
      if (position == rowStart ||
          !int.TryParse(expression.AsSpan(rowStart, position - rowStart), NumberStyles.None, CultureInfo.InvariantCulture, out int rowNumber) ||
          rowNumber < 1 || !columns.TryGetValue(columnName, out var column))
      {
        position = start;
        return false;
      }

      int rowIndex = rowNumber - 1;
      if (rowIndex >= column.Data.Count)
        return true;

      var cell = column.Data[rowIndex];
      if (cell.IsEmpty || cell.IsString && string.IsNullOrEmpty(cell.AsString()) ||
          cell.IsDouble && double.IsNaN(cell.AsDouble()))
        return true;
      if (cell.IsString)
      {
        var key = (column, rowIndex);
        if (!activeCells.Add(key))
        {
          position = start;
          return false;
        }

        try
        {
          if (!TryEvaluateCellFormula(cell.AsString(), columns, activeCells, out var nestedResult))
          {
            position = start;
            return false;
          }
          if (nestedResult.IsDouble && !double.IsNaN(nestedResult.AsDouble()))
            value = nestedResult.AsDouble();
          else if (!nestedResult.IsEmpty && !(nestedResult.IsDouble && double.IsNaN(nestedResult.AsDouble())))
          {
            position = start;
            return false;
          }
          return true;
        }
        finally
        {
          activeCells.Remove(key);
        }
      }
      if (!cell.IsDouble)
      {
        position = start;
        return false;
      }

      value = cell.AsDouble();
      return true;
    }

    static void SkipFormulaWhitespace(string expression, ref int position)
    {
      while (position < expression.Length && char.IsWhiteSpace(expression[position]))
        ++position;
    }

    void RetainOnlyDescribedWorksheetSheets()
    {
      foreach (var builder in _bookBuilders.Values)
      {
        if (builder.DescribedSheetNumbers.Count == 0)
          continue;

        var sheetsByNumber = builder.Sheets.ToDictionary(sheet => sheet.Number);
        var describedSheets = new List<Sheet>(builder.DescribedSheetNumbers.Count);
        foreach (var sheetNumber in builder.DescribedSheetNumbers)
          if (sheetsByNumber.Remove(sheetNumber, out var sheet))
            describedSheets.Add(sheet);

        foreach (var unresolvedSheet in sheetsByNumber.Values)
          UnresolvedDatasets.AddRange(unresolvedSheet.Columns);

        builder.Sheets.Clear();
        builder.Sheets.AddRange(describedSheets);
      }
    }

    static bool TryReadFormulaCellReference(string expression, ref int position,
        IReadOnlyDictionary<string, SpreadColumn> columns, out Variant value)
    {
      value = default;
      int columnStart = position;
      while (position < expression.Length && expression[position] is >= 'A' and <= 'Z' or >= 'a' and <= 'z')
        ++position;
      if (position == columnStart)
        return false;

      var columnName = expression[columnStart..position];
      int rowStart = position;
      while (position < expression.Length && expression[position] is >= '0' and <= '9')
        ++position;
      if (position == rowStart ||
          !int.TryParse(expression.AsSpan(rowStart, position - rowStart), NumberStyles.None, CultureInfo.InvariantCulture, out int rowNumber) ||
          rowNumber < 1 || !columns.TryGetValue(columnName, out var column))
        return false;

      int rowIndex = rowNumber - 1;
      if (rowIndex < column.Data.Count)
        value = column.Data[rowIndex];
      return true;
    }

    /// <summary>
    /// Reads the description of a dataset from the child records of the parent record that announces it.
    /// </summary>
    /// <param name="parent">The parent record in front of the envelope of the value block of the dataset.</param>
    /// <remarks>
    /// <para>
    /// The description is the run of child records that starts with the width record: the width record announces how
    /// many bytes an element of the value block occupies, the optional marker record and the name record behind it
    /// carry the name of the dataset, and the record behind the name announces the kind of the dataset.
    /// </para>
    /// <para>
    /// Which tags the marker and the name record carry follows the length of the width: the one byte width is
    /// followed by the marker <c>91</c> or the name <c>97</c>, the two byte width by <c>90</c> or <c>96</c>, and the
    /// three byte width by <c>8F</c> or <c>95</c>. Where a marker stands, the name record has the tag <c>82</c>, or
    /// <c>81</c> in the projects that pack several properties of a column into one record. Three-byte widths also
    /// occur for text/numeric columns and do not always indicate an unsigned type.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidDataException">The child records do not describe a dataset.</exception>
    static DatasetDescription ReadDatasetDescription(ParentRecord parent)
    {
      var records = FindDatasetRecords(parent.Children);
      if (records is null)
        throw new InvalidDataException($"The parent record at offset {parent.Offset:X} does not hold the element width record of a dataset.");

      var width = records.WidthRecord;
      var nameMarker = records.NameMarkerRecord;
      var nameRecord = records.NameRecord;

      var datasetName = ReadDatasetName(nameRecord, out bool hasLegacySharpS);
      if (records.NameTail is not null)
        datasetName += records.NameTail;

      var descriptor = records.DescriptorRecord;
      if (descriptor is null)
        throw new InvalidDataException($"The dataset descriptor record of the dataset {datasetName} at offset {parent.Offset:X} is missing.");

      // The first byte of the descriptor announces the class of the dataset and the second its kind; further bytes
      // behind the kind are not interpreted. The formula fixtures use 11 in place of 10, and CB 11 is observed on
      // worksheet columns too. The class takes many values - the corpus holds C8, C9, CA, CB, DB, E6, E7, E8, CE
      // and F3 - so it is not restricted; only the kind is validated. Some projects write the kind alone, without
      // the class byte in front of it.
      var descriptorPayload = descriptor.Payload.Span;
      if (descriptorPayload.Length < 1)
        throw new InvalidDataException($"The dataset descriptor record at offset {descriptor.Offset:X} does not have the shape of a dataset descriptor.");

      byte classByte = descriptorPayload.Length >= 2 ? descriptorPayload[0] : (byte)0;
      byte kindByte = descriptorPayload.Length >= 2 ? descriptorPayload[1] : descriptorPayload[0];

      bool isMatrix;
      if (kindByte is 0x10 or 0x11)
        isMatrix = false;
      else if (classByte != 0xCB && kindByte is 0x50 or 0x51)
        isMatrix = true;
      else
        throw new InvalidDataException($"The dataset descriptor record at offset {descriptor.Offset:X} announces the unknown dataset kind {kindByte:X2}.");

      // The legacy 50 kind is shared by matrix datasets and worksheet columns with a book_column name. Where the
      // class byte is missing, the name decides as well.
      if (kindByte == 0x50 && (classByte is 0xC8 or 0xC9 || descriptorPayload.Length == 1) &&
          TryReadWorksheetDatasetName(datasetName, out _, out _, out _))
        isMatrix = false;

      string windowName;
      string columnName;
      int sheetNumber;
      if (isMatrix)
      {
        ReadMatrixDatasetName(datasetName, out windowName, out sheetNumber);
        columnName = string.Empty;
      }
      else if (!TryReadWorksheetDatasetName(datasetName, out windowName, out columnName, out sheetNumber))
      {
        throw new InvalidDataException($"The worksheet dataset name {datasetName} does not follow the pattern book_column or book_column@sheet.");
      }

      return new DatasetDescription(width, nameMarker, nameRecord, descriptor, records.WidthBytes[0], datasetName, isMatrix, windowName, columnName, sheetNumber)
      {
        LegacyDisplayName = hasLegacySharpS && columnName.Length > 1 && columnName[^1] == '\u00DF' ? columnName[..^1] : null,
        // The column part of the name of a plot dataset carries the suffix behind a dot, e.g. Book1_I.Y2 for the
        // second y plot of the column Book1_I. The ten datasets of that form in the corpus all describe a plot of a
        // column that the same book holds, and the description of the sheet counts the columns without that suffix.
        IsPlotDataset = !isMatrix && columnName.Contains('.', StringComparison.Ordinal),
      };
    }

    /// <summary>Locates the records that describe a dataset among the children of its parent record.</summary>
    /// <param name="children">The children of the parent record that stands in front of the value block envelope.</param>
    /// <returns>The records of the description, or <see langword="null"/> when the children hold no name record
    /// announced by its tag.</returns>
    /// <remarks>
    /// <para>
    /// The name record is the anchor of the run, because its tag announces the number of width bytes: <c>97</c>,
    /// <c>96</c> and <c>95</c> stand for a one, two or three byte width. Where a marker record stands in front of the
    /// name, the name carries the tag <c>82</c> - or, in projects that write the properties of a column packed
    /// together, <c>81</c> - and the marker - <c>91</c>, <c>90</c>, <c>8F</c> or <c>92</c>, with one or two bytes of
    /// payload - carries the announcement instead.
    /// </para>
    /// <para>
    /// The width record is the child in front of the name record, or in front of the marker. Its tag is not fixed and
    /// its payload is not limited to the width: the fixture corpus uses <c>0x85</c> and keeps the width alone in the
    /// record, while other projects use <c>0x80</c>, <c>0x81</c> or <c>0x83</c> and pack further properties into the
    /// same record, so the width occupies the announced number of bytes at the end of the payload. Recognizing the
    /// record by its tag and a plausible width instead is not possible there, because the very same tags carry other
    /// one byte properties as well.
    /// </para>
    /// <para>
    /// A width record of at most three bytes holds nothing but the width and the display properties behind it, so its
    /// whole payload announces the width; the corpus has the two byte form <c>0A 14</c> behind a one byte
    /// announcement. Longer records pack other properties in front of the width, so the announced count selects the
    /// trailing bytes of those records.
    /// </para>
    /// <para>
    /// Only when no run follows that framing, a name record of the tags <c>91</c>, <c>90</c>, <c>8F</c> or <c>92</c> is
    /// accepted as well: such a record is too long to be a marker, and it is a name only when it holds nothing but
    /// text and a dataset descriptor follows it. The width record of that form keeps the width in front of its
    /// further properties.
    /// </para>
    /// <para>
    /// Two further forms of the name record are accepted. The tag <c>8C</c> is overloaded - it carries the name of a
    /// dataset in some projects and other properties elsewhere - so a record of that tag is a name only when it holds
    /// nothing but text and a dataset descriptor follows it. And where the record in front of a name of the tags
    /// <c>82</c> or <c>81</c> is not a name marker, some projects pack one or two property records between the width
    /// record and the name; the width record is then the last record in front of the name whose payload is long
    /// enough to hold the width and its display properties.
    /// </para>
    /// </remarks>
    static DatasetRecords? FindDatasetRecords(IReadOnlyList<IRecord> children) =>
        FindDatasetRecords(children, false) ?? FindDatasetRecords(children, true);

    /// <summary>Locates the records that describe a dataset, optionally accepting the relaxed name form.</summary>
    /// <param name="children">The children of the parent record that stands in front of the value block envelope.</param>
    /// <param name="markerTaggedName">Whether a name record that carries the tag of a name marker is accepted.</param>
    static DatasetRecords? FindDatasetRecords(IReadOnlyList<IRecord> children, bool markerTaggedName)
    {
      for (int i = 1; i < children.Count; ++i)
      {
        if (children[i] is not TLVRecord nameRecord)
          continue;

        int widthLength = nameRecord.Tag switch { 0x97 => 1, 0x96 => 2, 0x95 => 3, _ => 0 };
        bool widthIsLeading = false;
        TLVRecord? marker = null;
        bool scanBackwardsForWidth = false;

        if (nameRecord.Tag is 0x82 or 0x81)
        {
          // The announcement of such a name record stands in the marker record in front of it. Only a short record
          // can be that marker, which keeps the dataset descriptor - often tagged 8F - out.
          if (children[i - 1] is not TLVRecord markerCandidate || markerCandidate.Payload.Length is < 1 or > 2)
            continue;

          widthLength = markerCandidate.Tag switch { 0x91 => 1, 0x90 => 2, 0x8F => 3, 0x92 => 1, _ => 0 };
          if (widthLength == 0)
          {
            // The record in front of the name is not a name marker. Some projects pack one or two property records
            // between the width record and the name record, so the width record is found by scanning back instead.
            if (!IsDatasetNameRecord(nameRecord) || !HasDatasetDescriptorShape(children, i))
              continue;

            scanBackwardsForWidth = true;
          }
          else
          {
            // The tag 0x81 is not reserved for name records, so a run introduced by it is only accepted when the rest
            // of the run really describes a dataset: an unbroken text name and a dataset descriptor behind it.
            if (nameRecord.Tag == 0x81 &&
                (!IsDatasetNameRecord(nameRecord) || !HasDatasetDescriptorShape(children, i)))
              continue;

            marker = markerCandidate;
          }
        }
        else if (nameRecord.Tag == 0x8C)
        {
          // The tag 0x8C is overloaded: it carries the name of a dataset in some projects and other properties
          // elsewhere. It is a name only when it holds nothing but text and a dataset descriptor follows it. The
          // width record stands behind one or two property records, so it is found by scanning back.
          if (!IsDatasetNameRecord(nameRecord) || !HasDatasetDescriptorShape(children, i))
            continue;

          scanBackwardsForWidth = true;
        }
        else if (markerTaggedName && nameRecord.Tag is 0x91 or 0x90 or 0x8F or 0x92 && nameRecord.Payload.Length > 2)
        {
          // Some projects write the dataset name into a record of the very tag that introduces a name marker
          // elsewhere. Such a record is a name only when it is too long to be a marker, holds nothing but text, and
          // is followed by a dataset descriptor. Its width record keeps the width in front of its further
          // properties, as the record 85 07 08 14 00 B6 10 A8 BE in front of the name Book1_I.Y2 shows: the width 08
          // and the display properties 14 stand at the front, a value follows behind them.
          if (!IsDatasetNameRecord(nameRecord) || !HasDatasetDescriptorShape(children, i))
            continue;

          widthLength = 1;
          widthIsLeading = true;
        }
        else if (widthLength == 0)
        {
          continue;
        }

        int widthIndex = scanBackwardsForWidth
          ? FindWidthRecordIndexBehindName(children, i)
          : marker is null ? i - 1 : i - 2;
        if (widthIndex < 0 || children[widthIndex] is not TLVRecord widthRecord)
          continue;

        if (widthRecord.Payload.Length is >= 1 and <= 3)
          widthLength = widthRecord.Payload.Length;
        else if (widthRecord.Payload.Length < widthLength)
          continue;

        var descriptorIndex = DescriptorIndexBehindName(children, i);
        var descriptor = descriptorIndex >= 0 ? children[descriptorIndex] as TLVRecord : null;
        var nameTail = descriptorIndex == i + 2 ? NameTailText(children[i + 1] as UnknownRegionRecord) : null;
        int damagedTail = DamagedNameTail(nameRecord);
        if (descriptor is not null && damagedTail >= 0 && !IsDatasetDescriptorShape(descriptor))
          descriptor = null;
        if (descriptor is null && damagedTail >= 0)
          descriptor = RecoverDescriptorRecord(nameRecord, damagedTail);

        return new DatasetRecords(widthRecord, marker, nameRecord, descriptor, widthLength, widthIndex)
        {
          WidthIsLeading = widthIsLeading,
          NameTail = nameTail,
        };
      }

      return null;
    }

    /// <summary>Scans back from the name record for the width record of the dataset.</summary>
    /// <remarks>
    /// Some projects pack one or two property records between the width record and the name record, so the width
    /// record does not stand directly in front of the name. It is the last record in front of the name whose
    /// payload is long enough to hold the element width and the display properties behind it. Where the scan finds
    /// no record of the two or three byte form, a project can keep the element width alone in a one byte record
    /// three records in front of the name, as the dataset <c>Book1_C</c> does with the width record <c>84 01 0A</c>.
    /// </remarks>
    static int FindWidthRecordIndexBehindName(IReadOnlyList<IRecord> children, int nameIndex)
    {
      int limit = nameIndex - 3 < 0 ? 0 : nameIndex - 3;
      for (int j = nameIndex - 1; j >= limit; --j)
      {
        if (children[j] is TLVRecord record && record.Payload.Length is >= 2 and <= 3)
          return j;
      }

      // The compact form keeps the element width alone in a one byte record and packs two property records in front
      // of the name, so the width record stands three records in front of the name. The scan above looks for the
      // two and three byte forms only, so the one byte form is accepted behind them.
      if (nameIndex - 3 >= 0 && children[nameIndex - 3] is TLVRecord oneByteWidth && oneByteWidth.Payload.Length == 1)
        return nameIndex - 3;

      return -1;
    }

    /// <summary>Reports whether the record can hold the name of a dataset: either nothing but text, or the text and
    /// the bytes of a descriptor a damaged project merged into the record.</summary>
    static bool IsDatasetNameRecord(TLVRecord nameRecord) => IsUnbrokenText(nameRecord) || DamagedNameTail(nameRecord) >= 0;

    /// <summary>Gets the offset of the zero byte that separates a damaged name record from the bytes of the dataset
    /// descriptor it swallowed, or -1 when the record holds nothing but the name.</summary>
    /// <remarks>
    /// The two projects of the corpus that hold the dataset <c>DatenQuerbie_Bemerkungen</c> write a name record
    /// <c>DatenQuerbie_Bemerkungen 00 C8 10</c> where the 24 byte name and - in a record of their own, as every other
    /// dataset of the same project shows - the descriptor <c>C8 10 ...</c> belong. The record of the descriptor is
    /// gone, and the bytes of its payload stand behind a zero byte inside the name record: one project lost the last
    /// two bytes of that payload, the other kept all four. Since the projects are not cut - see
    /// <see cref="VerifyAnnouncedFileSize"/> - those bytes are taken as the descriptor of the dataset.
    /// </remarks>
    static int DamagedNameTail(TLVRecord nameRecord)
    {
      var payload = nameRecord.Payload.Span;
      int nul = payload.IndexOf((byte)0);
      int tailLength = payload.Length - nul - 1;
      if (nul <= 0 || tailLength is < 2 or > 4 || payload[nul + 2] is not (0x10 or 0x11 or 0x50 or 0x51) ||
          payload[nul + 1] == 0)
        return -1;

      foreach (var value in payload[..nul])
        if (value < 0x20 || value == 0x7F)
          return -1;

      return nul;
    }

    /// <summary>Frames the bytes a damaged name record swallowed as the dataset descriptor of the dataset.</summary>
    static TLVRecord RecoverDescriptorRecord(TLVRecord nameRecord, int nul)
    {
      var payload = nameRecord.Payload;
      return new TLVRecord
      {
        Offset = nameRecord.Offset + 2 + nul + 1,
        Tag = payload.Span[nul + 1],
        Payload = payload.Slice(nul + 1)
      };
    }

    /// <summary>Gets the index of the dataset descriptor that belongs to the name record, or -1 when the children
    /// hold none.</summary>
    /// <remarks>A record whose tag the parser does not frame is kept as an unknown region, and the corpus has such a
    /// record - the name <c>_A</c> of the dataset <c>A250</c>, written as <c>C0 35 02 5F 41</c> - between the name
    /// record and the descriptor.</remarks>
    static int DescriptorIndexBehindName(IReadOnlyList<IRecord> children, int nameIndex)
    {
      if (nameIndex + 1 >= children.Count)
        return -1;

      if (children[nameIndex + 1] is TLVRecord)
        return nameIndex + 1;

      return nameIndex + 2 < children.Count && children[nameIndex + 2] is TLVRecord ? nameIndex + 2 : -1;
    }

    /// <summary>Reports whether the record behind the name record has the two byte shape every dataset descriptor
    /// starts with.</summary>
    static bool HasDatasetDescriptorShape(IReadOnlyList<IRecord> children, int nameIndex) =>
        DescriptorIndexBehindName(children, nameIndex) is var index && index >= 0 &&
        IsDatasetDescriptorShape(children[index] as TLVRecord);

    /// <summary>Reads the text a record of a two byte tag carries behind its length byte, or <see langword="null"/>
    /// when the record holds no such text.</summary>
    /// <remarks>The corpus splits the name of a dataset between the name record and a record of the tags <c>C0</c>
    /// and <c>C1</c>: <c>95 04 A250</c> followed by <c>C0 35 02 5F 41</c> names the column <c>A</c> of the book
    /// <c>A250</c>, just as the neighbouring datasets written as one name record name the columns of the books
    /// <c>A250556</c> and <c>A250557</c>.</remarks>
    static string? NameTailText(UnknownRegionRecord? record)
    {
      if (record is null)
        return null;

      var payload = record.Payload.Span;
      if (payload.Length < 4 || payload[0] is not >= 0xC0 and <= 0xC3 || payload.Length != 3 + payload[2])
        return null;

      var text = payload[3..];
      foreach (var value in text)
        if (value < 0x20 || value == 0x7F)
          return null;

      return LegacyShortNameEncoding.GetString(text);
    }

    /// <summary>Reports whether the payload of a record holds no control byte and is therefore a plausible name.</summary>
    static bool IsUnbrokenText(TLVRecord record)
    {
      foreach (var value in record.Payload.Span)
        if (value < 0x20 || value == 0x7F)
          return false;

      return true;
    }

    /// <summary>Reports whether a record has the two byte shape every dataset descriptor starts with.</summary>
    static bool IsDatasetDescriptorShape(TLVRecord? record) =>
      record is not null && record.Payload.Length >= 2 && record.Payload.Span[1] is 0x10 or 0x11 or 0x50 or 0x51;

    /// <summary>Decodes the name of a dataset, which Origin writes one byte per character.</summary>
    /// <remarks>The name is not UTF-8: it holds the characters of the code page of the machine that wrote the
    /// project, so the byte <c>DF</c> is the sharp s of a German name.</remarks>
    static string ReadDatasetName(TLVRecord nameRecord, out bool hasLegacySharpS)
    {
      var payload = nameRecord.Payload.Span;
      if (DamagedNameTail(nameRecord) is var nul && nul >= 0)
        payload = payload[..nul];

      hasLegacySharpS = payload.Contains((byte)0xDF);
      var name = LegacyShortNameEncoding.GetString(payload);

      if (name.Length == 0)
        throw new InvalidDataException($"The dataset name record at offset {nameRecord.Offset:X} is empty.");

      foreach (var character in name)
        if (char.IsControl(character))
          throw new InvalidDataException($"The dataset name at offset {nameRecord.Offset:X} holds a control character.");

      return name;
    }

    /// <summary>Splits the name of a worksheet dataset into its book, column and sheet number parts.</summary>
    /// <remarks>
    /// The book name is the part in front of the only underscore of the name, the column name is the part behind it,
    /// and the sheet number is the number behind the at sign; it is 1 when the name holds no at sign.
    /// </remarks>
    static bool TryReadWorksheetDatasetName(string datasetName, out string bookName, out string columnName, out int sheetNumber)
    {
      bookName = columnName = string.Empty;
      int separator = datasetName.IndexOf('_');
      int suffix = separator < 0 ? -1 : datasetName.IndexOf('@', separator + 1);
      int columnEnd = suffix < 0 ? datasetName.Length : suffix;
      sheetNumber = 1;

      if (separator <= 0 || separator != datasetName.LastIndexOf('_') || separator == datasetName.Length - 1 ||
          datasetName.AsSpan(0, separator).Contains('@') || columnEnd == separator + 1 ||
          suffix >= 0 && (!int.TryParse(datasetName.AsSpan(suffix + 1), NumberStyles.None, CultureInfo.InvariantCulture, out sheetNumber) || sheetNumber < 1))
        return false;

      bookName = datasetName[..separator];
      columnName = datasetName[(separator + 1)..columnEnd];
      return true;
    }

    /// <summary>Splits the name of a matrix dataset into its matrix and sheet number parts.</summary>
    /// <remarks>
    /// A matrix dataset is named after its matrix; the number behind an at sign selects the sheet of that matrix,
    /// just like it does in the name of a worksheet dataset. No dataset of the fixture corpus uses that suffix, so
    /// the rule is taken from the reader of the older <c>.opj</c> format.
    /// </remarks>
    static void ReadMatrixDatasetName(string datasetName, out string matrixName, out int sheetNumber)
    {
      int suffix = datasetName.IndexOf('@');
      sheetNumber = 1;

      if (suffix == 0 || suffix > 0 && (!int.TryParse(datasetName.AsSpan(suffix + 1), NumberStyles.None, CultureInfo.InvariantCulture, out sheetNumber) || sheetNumber < 1))
        throw new InvalidDataException($"The matrix dataset name {datasetName} does not follow the pattern matrix or matrix@sheet.");

      matrixName = suffix < 0 ? datasetName : datasetName[..suffix];
    }

    /// <summary>The parts of a dataset description that were located in the child records of a parent record.</summary>
    /// <param name="WidthRecord">The record that announces how many bytes an element of the value block occupies.</param>
    /// <param name="NameMarkerRecord">The record between the width record and the name record, or <see langword="null"/> when the name follows the width record directly.</param>
    /// <param name="NameRecord">The record that holds the name of the dataset.</param>
    /// <param name="DescriptorRecord">The record behind the name record that announces the kind of the dataset.</param>
    /// <param name="ElementWidth">The number of bytes an element of the value block occupies.</param>
    /// <param name="DatasetName">The name of the dataset as it is stored in the file.</param>
    /// <param name="IsMatrix">Whether the dataset holds the cells of a matrix sheet instead of the values of a worksheet column.</param>
    /// <param name="WindowName">The name of the book or matrix the dataset belongs to.</param>
    /// <param name="ColumnName">The name of the column of a worksheet dataset; empty for a matrix dataset.</param>
    /// <param name="SheetNumber">The one-based number of the sheet the dataset belongs to.</param>
    private sealed record DatasetDescription(TLVRecord WidthRecord, TLVRecord? NameMarkerRecord, TLVRecord NameRecord,
        TLVRecord DescriptorRecord, byte ElementWidth, string DatasetName, bool IsMatrix, string WindowName, string ColumnName, int SheetNumber)
    {
      public string? LegacyDisplayName { get; init; }

      /// <summary>Tells whether the dataset holds the values of a plot of a column instead of the values of a column
      /// of a sheet. Such a dataset is named after its column with a suffix behind a dot, e.g. <c>Book1_I.Y2</c>, and
      /// the description of the sheet does not count it among its columns.</summary>
      public bool IsPlotDataset { get; init; }
    }

    /// <summary>
    /// The records that describe a dataset, located among the children of the parent record in front of its value block.
    /// </summary>
    /// <param name="WidthRecord">The record that announces the element width; the width itself is the last
    /// <see cref="WidthLength"/> bytes of its payload.</param>
    /// <param name="NameMarkerRecord">The record between the width record and the name record, or <see langword="null"/>
    /// when the name follows the width record directly.</param>
    /// <param name="NameRecord">The record that holds the name of the dataset and announces the width length by its tag.</param>
    /// <param name="DescriptorRecord">The record behind the name record that announces the kind of the dataset, or
    /// <see langword="null"/> when the children hold none.</param>
    /// <param name="WidthLength">The number of bytes the element width occupies, as announced by the tags of the name
    /// and marker records.</param>
    /// <param name="WidthIndex">The position of the width record among the children, which is where the type header and
    /// the populated-extent marker stand in front of.</param>
    private sealed record DatasetRecords(TLVRecord WidthRecord, TLVRecord? NameMarkerRecord, TLVRecord NameRecord,
        TLVRecord? DescriptorRecord, int WidthLength, int WidthIndex)
    {
      /// <summary>Gets the bytes that announce the element width: the last <see cref="WidthLength"/> bytes of the
      /// payload of the width record, or the first ones when <see cref="WidthIsLeading"/> is set.</summary>
      public ReadOnlySpan<byte> WidthBytes => WidthIsLeading
        ? WidthRecord.Payload.Span[..WidthLength]
        : WidthRecord.Payload.Span.Slice(WidthRecord.Payload.Length - WidthLength, WidthLength);

      /// <summary>Tells whether the width stands in front of the further properties of the width record instead of
      /// behind them.</summary>
      public bool WidthIsLeading { get; init; }

      /// <summary>Gets the text that continues the name of <see cref="NameRecord"/>, or <see langword="null"/> when
      /// the name is complete within that record.</summary>
      public string? NameTail { get; init; }
    }

    /// <summary>Holds a book while its datasets are read, because a sheet record is immutable and is therefore replaced
    /// whenever a column is added to it.</summary>
    private sealed class BookBuilder
    {
      /// <summary>Initializes a new instance of <see cref="BookBuilder"/> and publishes its sheet list in the book.</summary>
      /// <param name="name">The name of the book.</param>
      public BookBuilder(string name)
      {
        Book = new Book { Name = name };
        Book.Sheets = Sheets;
      }

      /// <summary>Gets the book of this builder.</summary>
      public Book Book { get; }

      /// <summary>Gets the sheets of the book, ordered by their dataset sheet number while parsing.</summary>
      public List<Sheet> Sheets { get; } = [];

      /// <summary>Gets sheet identifiers in the order their window descriptions occur.</summary>
      public List<int> DescribedSheetNumbers { get; } = [];

      /// <summary>Returns the position of the sheet with the given number, inserting empty sheets for the numbers that are missing.</summary>
      /// <param name="number">The one-based sheet number.</param>
      public int GetOrCreateSheetPosition(int number)
      {
        for (int i = 0; i < Sheets.Count; ++i)
          if (Sheets[i].Number == number)
            return i;

        // The sheet number is the only thing the dataset names tell about a sheet, so a number that was skipped
        // yields an empty sheet and keeps the position of a sheet in the list tied to its number.
        while (Sheets.Count == 0 || Sheets[^1].Number < number)
          Sheets.Add(new Sheet(Sheets.Count == 0 ? 1 : Sheets[^1].Number + 1, null, Array.Empty<SpreadColumn>()));

        return Sheets.Count - 1;
      }
    }



    /// <summary>Represents a top-level window with common metadata and appearance settings.</summary>
    public class Window
    {
      /// <summary>Name of the window.</summary>
      public string Name;

      /// <summary>
      /// The long name associated with the window (can contain special chars).
      /// </summary>
      public string LongName;

      /// <summary>
      /// The comment associated with the window.
      /// </summary>
      public string Comment;

      /// <summary>Project tree path of the folder the window is stored in.</summary>
      public string FolderName;

      /// <summary>Which title is displayed for the window.</summary>
      public WindowTitle Title;

      /// <summary>Rectangle that defines the window frame.</summary>
      public Rect FrameRect;

      /// <summary>Creation timestamp of the window.</summary>
      public DateTimeOffset CreationDate;

      /// <summary>Last modification timestamp of the window.</summary>
      public DateTimeOffset ModificationDate;

      /// <summary>
      /// Gets the record that describes the window, or <see langword="null"/> while the window is only announced by
      /// its datasets and has no description of its own yet.
      /// </summary>
      internal WindowRecord? DescriptionRecord;

      /// <summary>
      /// Gets or sets the bytes of the PNG preview image associated with the window, or empty when the window has
      /// no preview image. The bytes span the complete PNG image from its signature to the end of its IEND chunk.
      /// </summary>
      internal ReadOnlyMemory<byte> PreviewImageBytes { get; set; }

      /// <summary>
      /// Indicated whether or not a preview image is available for this window.
      /// </summary>
      public bool IsPreviewImageAvailable => !PreviewImageBytes.IsEmpty;

      /// <summary>Returns a read-only stream over the PNG preview image of the window.</summary>
      /// <exception cref="InvalidOperationException">The window has no preview image.</exception>
      protected Stream OpenPreviewImageStream()
      {
        if (PreviewImageBytes.IsEmpty)
          throw new InvalidOperationException($"The window \"{Name}\" has no preview image.");

        return new MemoryStream(PreviewImageBytes.ToArray());
      }
    }


    /// <summary>A worksheet book (workbook) assembled from the dataset names of its columns.</summary>
    public class Book : Window
    {
      /// <summary>Gets or sets the book's sheets, addressable by their one-based sheet numbers.</summary>
      public IReadOnlyList<Sheet> Sheets { get; set; } = Array.Empty<Sheet>();

      /// <summary>Returns a read-only stream over the PNG preview image associated with the book.</summary>
      /// <exception cref="InvalidOperationException">The book has no preview image.</exception>
      public Stream GetPreviewImageStream() => OpenPreviewImageStream();
    }

    /// <summary>A simple note window containing text.</summary>
    public class Note : Window
    {
      /// <summary>Text content of the note.</summary>
      public string Text;


    }

    /// <summary>A graph window.</summary>
    public class Graph : Window
    {
      /// <summary>Returns a read-only stream over the PNG preview image associated with the graph.</summary>
      /// <exception cref="InvalidOperationException">The graph has no preview image.</exception>
      public Stream GetPreviewImageStream() => OpenPreviewImageStream();
    }

    /// <summary>Represents a matrix window containing one or more sheets.</summary>
    public class Matrix : Window
    {
      /// <summary>
      /// Defines the supported header display modes for a matrix.
      /// </summary>
      public enum HeaderViewType
      {
        /// <summary>Show column and row headers.</summary>
        ColumnRow,

        /// <summary>Show X and Y headers.</summary>
        XY
      };

      /// <summary>Index of the active sheet in the matrix.</summary>
      public int ActiveSheet;

      /// <summary>Header view type used by the matrix.</summary>
      public HeaderViewType Header;

      /// <summary>Sheets that belong to this matrix.</summary>
      public List<MatrixSheet> Sheets = [];

      /// <summary>Gets the datasets that hold the encoded cell values of the sheets, in the order in which they occur in the file.</summary>
      public List<SpreadColumn> Datasets { get; } = [];

      /// <summary>Initializes a new instance of <see cref="Matrix"/>.</summary>
      public Matrix()
      {
        ActiveSheet = 0;
        Header = HeaderViewType.ColumnRow;
      }

      /// <summary>Returns a read-only stream over the PNG preview image associated with the matrix.</summary>
      /// <exception cref="InvalidOperationException">The matrix has no preview image.</exception>
      public Stream GetPreviewImageStream() => OpenPreviewImageStream();
    }


    /// <summary>A worksheet sheet, identified by the sheet number encoded in the dataset names.</summary>
    public record Sheet(int Number, int? RowCount, IReadOnlyList<SpreadColumn> Columns)
    {
      /// <summary>Gets or sets the sheet name; empty when it was not recovered.</summary>
      public string Name { get; set; } = string.Empty;
    }


    /// <summary>
    /// Represents a single column of a worksheet: its recovered metadata, the raw encoded data of its value
    /// block, and the cell values decoded from that block.
    /// </summary>
    /// <remarks>
    /// Every member is unresolved right after construction and is filled in only by the parser pass that proves it.
    /// A member that cannot be proven stays <see langword="null"/> when its type offers no value meaning
    /// "unknown", which is the case for <see cref="ValueType"/>, <see cref="DeserializedDataType"/>, the row count
    /// and the decoded values. Members whose type does have a neutral value keep that value instead:
    /// <see cref="SpreadColumnType.Ignore"/> for an unknown plot role, <see cref="ValueTypeSpecification.Numeric_Decimal"/>
    /// for an unknown format, the empty string for an unknown text and 0 for an unknown number or display width.
    /// </remarks>
    public class SpreadColumn : Altaxo.Serialization.Origin.SpreadColumn
    {
      /// <summary>Gets the recovered formula expression, or null when no formula was recovered.</summary>
      public string? Formula => Command;

      /// <summary>Initializes a new instance of <see cref="SpreadColumn"/> with every member unresolved.</summary>
      /// <param name="name">Name of the column; empty while the column has no resolved dataset name.</param>
      /// <param name="index">Index of the column within its sheet.</param>
      public SpreadColumn(string name = "", int index = 0)
      {
        Name = name;
        Index = index;
        // The display settings below are the defaults Origin applies to a column whose format records are missing.
        SignificantDigits = 6;
        DecimalPlaces = 6;
        NumericDisplayType = NumericDisplayType.DefaultDecimalDigits;
      }

      /// <summary>Initializes a new instance from a dataset located in the project stream, keeping its raw data.</summary>
      /// <param name="datasetName">The dataset name as stored in the file, e.g. <c>Book1_A</c> for sheet 1 or <c>Book1_A@2</c> for sheet 2.</param>
      /// <param name="elementWidth">The element width byte of the width record that introduced the dataset.</param>
      /// <param name="descriptorRecords">The records that make up the dataset header.</param>
      /// <param name="dataStartRecord">The record in which the value block starts.</param>
      /// <param name="dataOffset">The byte offset of the value block within the file, i.e. just behind the envelope's two byte block prefix.</param>
      /// <param name="candidateDataLength">The element count announced by the envelope, when the envelope carries one.</param>
      /// <param name="candidateData">The bytes the scanner could provide for the value block.</param>
      public SpreadColumn(string datasetName, byte elementWidth, IReadOnlyList<IRecord> descriptorRecords,
          IRecord dataStartRecord, int dataOffset, ulong? candidateDataLength, ReadOnlyMemory<byte>? candidateData)
          : this()
      {
        DatasetName = datasetName;
        ElementWidth = elementWidth;
        DescriptorRecords = descriptorRecords;
        DataStartRecord = dataStartRecord;
        DataOffset = dataOffset;
        CandidateDataLength = candidateDataLength;
        CandidateData = candidateData;
      }


      /// <summary>Gets the candidate worksheet short name when the dataset has a legacy trailing sharp s.</summary>
      internal string? LegacyDisplayName { get; init; }

      // The members below keep the raw, partly unproven view of the dataset so that a later pass, or a later
      // investigation, can re-examine the bytes the value block was decoded from.
      /// <summary>Gets the element width byte: 1, 2, 4, 8, 16, 50 or 10 (text/numeric) select the value block layout.</summary>
      internal byte ElementWidth { get; init; }
      /// <summary>Gets the records that form the dataset header, from the first recognized header record up to the value block envelope.</summary>
      internal IReadOnlyList<IRecord> DescriptorRecords { get; init; }
      /// <summary>Gets the record in which the value block starts.</summary>
      internal IRecord? DataStartRecord { get; init; }
      /// <summary>Gets the file offset of the value block, i.e. the offset just behind the envelope's two byte block prefix.</summary>
      internal int DataOffset { get; init; }
      /// <summary>Gets the element count announced by the envelope, or <see langword="null"/> when the envelope does not carry one.</summary>
      internal ulong? CandidateDataLength { get; init; }
      // The length and bytes are hypotheses; neither establishes a native block boundary.
      /// <summary>Gets the bytes the scanner made available for the value block, or <see langword="null"/> when they were not available.</summary>
      internal ReadOnlyMemory<byte>? CandidateData { get; init; }
      /// <summary>Gets or sets the records that carry the column designation and value type; <see langword="null"/> when not recovered.</summary>
      internal IReadOnlyList<IRecord>? TypeDescriptorRecords { get; set; }
    }

  }
}
