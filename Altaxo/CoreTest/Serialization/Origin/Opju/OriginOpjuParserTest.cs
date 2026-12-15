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
using System.IO;
using System.Linq;
using Xunit;
using ItemType = Altaxo.Serialization.Origin.Opju.OriginOpjuParser.ValueBlockItemType;

namespace Altaxo.Serialization.Origin.Opju
{
  /// <summary>Tests parsing and record boundaries in OPJU project files.</summary>
  public class OriginOpjuParserTest
  {
    /// <summary>Checks real project headers without changing the caller's position.</summary>
    [Theory]
    [InlineData("4.3380")]
    [InlineData("4.3683")]
    public void CheckFileRecognizesFixtureHeaders(string version)
    {
      var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Serialization", "Origin", "TestFiles", version, "OneWorksheet.opju");
      using var stream = File.OpenRead(path);
      stream.Position = 5;
      Assert.Equal((true, version), OriginOpjuParser.CheckFile(stream));
      Assert.Equal(5, stream.Position);
      Assert.Equal((int)' ', stream.ReadByte());
    }

    /// <summary>Header recognition does not require the project body or a supported format version.</summary>
    [Fact]
    public void CheckFileDoesNotParseTheBody()
    {
      using var stream = CreateTemporaryFile(System.Text.Encoding.ASCII.GetBytes("CPYUA 4.9999 1\n1234567"));
      Assert.Equal((true, "4.9999"), OriginOpjuParser.CheckFile(stream));
      Assert.Equal(0, stream.Position);
    }

    /// <summary>Rejects invalid or incomplete headers and preserves the stream position.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("CPYUA 4.3683 1")]
    [InlineData("CPYUA 4.3683 1\n123456")]
    [InlineData("CPYUB 4.3683 1\n1234567")]
    [InlineData("CPYUA 4.3683 nope\n1234567")]
    [InlineData("CPYUA 4.3683\n1234567")]
    public void CheckFileRejectsInvalidHeaders(string contents)
    {
      using var stream = CreateTemporaryFile(System.Text.Encoding.ASCII.GetBytes(contents));
      stream.Position = stream.Length;
      Assert.Equal((false, string.Empty), OriginOpjuParser.CheckFile(stream));
      Assert.Equal(stream.Length, stream.Position);
    }

    /// <summary>The header length limit matches the project parser's limit.</summary>
    [Theory]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void CheckFileEnforcesHeaderLengthLimit(int lineLength, bool expected)
    {
      var line = "CPYUA 4.3683 1".PadRight(lineLength, ' ');
      using var stream = CreateTemporaryFile(System.Text.Encoding.ASCII.GetBytes(line + "\n1234567"));
      Assert.Equal((expected, expected ? "4.3683" : string.Empty), OriginOpjuParser.CheckFile(stream));
      Assert.Equal(0, stream.Position);
    }

    /// <summary>Creates a temporary readable file that is deleted when closed.</summary>
    private static FileStream CreateTemporaryFile(byte[] contents)
    {
      var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".opju");
      var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
      stream.Write(contents);
      stream.Position = 0;
      return stream;
    }

    /// <summary>Verifies that every OPJU fixture parses without an exception.</summary>
    [Fact]
    public void AllFilesCanBeParsedWithoutExceptions()
    {
      var dir = new DirectoryInfo(GetTestFilesDirectory());
      var files = dir.GetFiles("*.opju", SearchOption.AllDirectories);

      // Collects the failure of every file instead of stopping at the first one, so that one run shows all
      // fixture files that are not yet understood by the parser.
      var failures = new List<string>();

      foreach (var file in files)
      {
        try
        {
          using var stream = file.OpenRead();
          var parser = new OriginOpjuParser();
          parser.ParseIntoRecords(stream);
          Assert.Equal("4.3683", parser.FormatVersion);
        }
        catch (Exception ex)
        {
          failures.Add($"{file.FullName}: {ex.Message}");
        }
      }

      Assert.True(failures.Count == 0, string.Join(Environment.NewLine + Environment.NewLine, failures));
    }





    /// <summary>Checks section markers and boundaries in every OPJU fixture.</summary>
    [Fact]
    public void SectionMarkersFrameWindowAndNotesFolderSectionsForEveryProject()
    {
      var directory = new DirectoryInfo(GetTestFilesDirectory());
      var files = directory.GetFiles("*.opju", SearchOption.AllDirectories);
      Assert.NotEmpty(files);

      foreach (var file in files)
      {
        using var stream = file.OpenRead();
        var records = new OriginOpjuParser().ParseIntoRecords(stream);
        var windowHeader = Assert.Single(records.OfType<OriginOpjuParser.WindowSectionHeaderRecord>());
        var windowTerminator = Assert.Single(records.OfType<OriginOpjuParser.WindowSectionTerminatorRecord>());
        var noteHeader = Assert.Single(records.OfType<OriginOpjuParser.NoteSectionHeaderRecord>());
        var noteTerminator = Assert.Single(records.OfType<OriginOpjuParser.NoteSectionTerminatorRecord>());

        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00 }, windowHeader.Payload.ToArray());
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00 }, windowTerminator.Payload.ToArray());
        Assert.Equal(windowTerminator.NextOffset, noteHeader.Offset);
        Assert.Equal(new byte[] { 0x00, 0x0A, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00 }, noteHeader.Payload.ToArray());
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00 }, noteTerminator.Payload.ToArray());

        var windows = records.OfType<OriginOpjuParser.WindowRecord>().ToList();
        if (windows.Count == 0)
          Assert.Equal(windowHeader.NextOffset, windowTerminator.Offset);
        else
          Assert.Equal(windowHeader.NextOffset, windows[0].Offset);

        var firstNoteOrResultsLog = records.First(record => record is OriginOpjuParser.NoteRecord or OriginOpjuParser.ResultsLogRecord);
        Assert.Equal(noteHeader.NextOffset, firstNoteOrResultsLog.Offset);
        var resultsLog = Assert.Single(records.OfType<OriginOpjuParser.ResultsLogRecord>());
        Assert.Equal(resultsLog.NextOffset, noteTerminator.Offset);
      }
    }



    /// <summary>
    /// The entry of a window ends with the preview image of that window: behind the description stand the long name
    /// and the storage entries of the window, and behind them stands the image the image table announces. A single
    /// 0x0A byte behind the image is followed by the description of the next window, and behind the image of the last
    /// window stands the terminator that closes the section. This fixture holds nine matrix windows.
    /// </summary>
    [Fact]
    public void WindowsAreSeparatedByTheirPreviewImages()
    {
      var data = ReadFixtureBytes("Matrix2x3OfDifferentTypes.opju");
      var records = ParseBytes(data);

      var windows = records.OfType<OriginOpjuParser.WindowRecord>().ToList();
      var images = records.OfType<OriginOpjuParser.PngRecord>().ToList();

      Assert.Equal(new[] { "MDouble", "MReal", "MShort", "MLong", "MChar", "MByte", "MUShort", "MULong", "MComplex" }, windows.Select(w => w.Name));
      Assert.Equal(windows.Count, images.Count);

      for (int i = 0; i < windows.Count; ++i)
      {
        // The image of a window stands behind the description of that window, and a single 0x0A byte closes it.
        Assert.True(images[i].Offset >= windows[i].NextOffset);
        Assert.Equal((byte)0x0A, data[images[i].NextOffset]);

        if (i + 1 < windows.Count)
          Assert.Equal(images[i].NextOffset + 1, windows[i + 1].Offset);
        else
          Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00 }, data.AsSpan(images[i].NextOffset + 1, 7).ToArray());
      }
    }


    /// <summary>
    /// Every file of the fixture corpus either starts its window section with a window description or leaves the
    /// section empty. Every description is closed by the preview image of its window, and the images of the image
    /// table follow the order of the descriptions: the image with index k stands behind the description with index k
    /// and in front of the description with index k+1. Behind the image of the last window stands the terminator of
    /// the section.
    /// </summary>
    [Fact]
    public void EveryWindowDescriptionIsClosedByItsPreviewImage()
    {
      var dir = new DirectoryInfo(GetTestFilesDirectory());

      foreach (var file in dir.GetFiles("*.opju", SearchOption.AllDirectories))
      {
        var data = File.ReadAllBytes(file.FullName);
        using var stream = file.OpenRead();
        var records = new OriginOpjuParser().ParseIntoRecords(stream);

        var windows = records.OfType<OriginOpjuParser.WindowRecord>().ToList();
        var images = records.OfType<OriginOpjuParser.PngRecord>().ToList();

        // A described window has exactly one preview image, and a project without described windows has none.
        Assert.Equal(images.Count, windows.Count);
        if (windows.Count == 0)
          continue;

        Assert.All(windows, window =>
        {
          Assert.Equal(0x80, window.Tag);
          Assert.NotEmpty(window.Name);
          Assert.All(window.Name, nameByte => Assert.True(nameByte >= ' ' && nameByte <= '~'));
          Assert.True(window.Children.Count >= 4, file.Name + ": the window description holds too few child records.");
        });

        for (int i = 0; i < windows.Count; ++i)
        {
          Assert.True(images[i].Offset >= windows[i].NextOffset, file.Name + ": the preview image does not stand behind the window description.");
          Assert.Equal((byte)0x0A, data[images[i].NextOffset]);

          if (i + 1 < windows.Count)
            Assert.Equal(images[i].NextOffset + 1, windows[i + 1].Offset);
          else
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A, 0x00 }, data.AsSpan(images[i].NextOffset + 1, 7).ToArray());
        }
      }
    }







    /// <summary>
    /// The preview image that closes a window description is announced by the image table: an image table with fewer
    /// images than the project has window descriptions leaves a window description unclosed and is rejected.
    /// </summary>
    [Fact]
    public void WindowDescriptionWithoutPreviewImageIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheetOneMatrix.opju");
      var table = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.ImageTableRecord>());

      // The table announces two images; announcing one image leaves the second window description unclosed.
      BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(table.Offset, 4), 1);
      BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(table.Offset + 12, 4), 16);

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("not closed by a preview image", ex.Message);
    }

    /// <summary>
    /// A single 0x0A byte behind the preview image of a window closes the image and separates it from the next window
    /// description, so a preview image that is not closed that way is rejected.
    /// </summary>
    [Fact]
    public void PreviewImageThatIsNotClosedByItsEndMarkerIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var image = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.PngRecord>());

      data[image.NextOffset] = 0x00;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("is not closed by 0x0A", ex.Message);
    }

    /// <summary>
    /// The window section is closed by the same terminator that closes the data column section, so a project whose
    /// window section is not terminated is rejected.
    /// </summary>
    [Fact]
    public void WindowSectionWithoutTerminatorIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var image = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.PngRecord>());

      // Behind the 0x0A that closes the image stands the terminator of the window section; breaking its 0x0A byte
      // leaves the section open.
      data[image.NextOffset + 1 + 5] = 0x00;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("terminator of the window section", ex.Message);
    }

    /// <summary>
    /// The values of a literal run are stored with a width dependent encoding: one byte for an element width of 1, two
    /// bytes little endian for an element width of 2, and a variable length integer for an element width of 4. The run
    /// control value 0B of these columns announces six literal values, and the item count 06 bounds the block although
    /// the envelope announces no byte count for integer columns.
    /// </summary>
    [Fact]
    public void IntegerValuesOfALiteralRunAreStoredWidthDependent()
    {
      var records = ParseFixtureFile("Matrix2x3OfDifferentTypes.opju");
      var blocks = records.OfType<OriginOpjuParser.ValueBlockRecord>().ToDictionary(b => b.Item.ItemType);

      Assert.Equal(new byte[] { 0x0A, 0x05, 0x06, 0x0B, 0x0B, 0x00, 0x0C, 0x00, 0x15, 0x00, 0x16, 0x00, 0x1F, 0x00, 0x20, 0x00 }, blocks[ItemType.Int16].Payload.ToArray());
      Assert.Equal(new byte[] { 0x0A, 0x05, 0x06, 0x0B, 0x16, 0x18, 0x2A, 0x2C, 0x3E, 0x40 }, blocks[ItemType.Int32].Payload.ToArray());
      Assert.Equal(new byte[] { 0x0A, 0x05, 0x06, 0x0B, 0x0B, 0x0C, 0x15, 0x16, 0x1F, 0x20 }, blocks[ItemType.SByte].Payload.ToArray());
      Assert.All(blocks.Values, b => Assert.Equal(6u, b.ItemCount));
    }

    /// <summary>
    /// The single value of a run of equal values uses the same width dependent encoding as the values of a literal run.
    /// The missing value of a column is stored as all bits set: as the two bytes FF FF in a 16 bit column, and as the
    /// five bytes FF FF FF FF 0F in a 32 bit column - which is a variable length integer, not four raw bytes.
    /// </summary>
    [Fact]
    public void MissingIntegerValuesAreStoredWidthDependent()
    {
      var records = ParseFixtureFile("WksDifferentNumericColumns.opju");
      var blocks = records.OfType<OriginOpjuParser.ValueBlockRecord>().ToDictionary(b => b.Item.ItemType);

      // Run control 0D announces seven literal values, the second of them the missing value FF FF, and run control
      // 2E announces 23 equal values stored once as 00 00: 30 items in total.
      Assert.Equal(new byte[] { 0x0A, 0x05, 0x1E, 0x0D, 0x01, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2E, 0x00, 0x00 }, blocks[ItemType.UInt16].Payload.ToArray());

      // The missing value of the 32 bit column is the variable length integer FF FF FF FF 0F.
      Assert.Equal(new byte[] { 0x0A, 0x05, 0x1E, 0x0D, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2E, 0x00 }, blocks[ItemType.UInt32].Payload.ToArray());

      Assert.Equal(30u, blocks[ItemType.UInt16].ItemCount);
      Assert.Equal(30u, blocks[ItemType.UInt32].ItemCount);
    }

    /// <summary>
    /// The preview record points to the image table with an absolute offset. The table announces the number of images
    /// and the byte count of its entries, which is always 16 bytes per entry, and every entry frames a complete PNG
    /// image stored elsewhere in the file. The entries need not stand in file order, but the images are reported in
    /// ascending offset order and their table stands behind all of them.
    /// </summary>
    [Theory]
    [InlineData("OneWorksheet.opju", 1)]
    [InlineData("OneWorksheetOneMatrix.opju", 2)]
    [InlineData("TwoWorksheets.opju", 2)]
    [InlineData("WksThreeGroups.opju", 4)]
    [InlineData("Matrix2x3OfDifferentTypes.opju", 9)]
    public void ImageTableListsEveryEmbeddedPng(string file, int imageCount)
    {
      var records = ParseFixtureFile(file);

      var table = Assert.Single(records.OfType<OriginOpjuParser.ImageTableRecord>());
      Assert.Equal(imageCount, table.ImageCount);
      Assert.Equal(16 + 16 * imageCount, table.Length);

      // The header announces the number of entries and their byte count; the four bytes in between hold zero.
      Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, table.Payload.Span.Slice(8, 4).ToArray());
      Assert.Equal(16 * imageCount, BitConverter.ToInt32(table.Payload.Span.Slice(12, 4)));

      var pngs = records.OfType<OriginOpjuParser.PngRecord>().ToList();
      Assert.Equal(imageCount, pngs.Count);
      Assert.All(pngs, png =>
      {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png.Payload.Span[..8].ToArray());
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 }, png.Payload.Span[^12..].ToArray());
      });

      // Every entry of the table names one of the images, and the images never overlap.
      var entries = Enumerable.Range(0, imageCount)
          .Select(i => (Offset: BitConverter.ToInt64(table.Payload.Span.Slice(16 + 16 * i, 8)), Length: BitConverter.ToInt64(table.Payload.Span.Slice(16 + 16 * i + 8, 8))))
          .ToList();
      Assert.Equal(entries.Select(e => e.Offset).OrderBy(o => o), pngs.Select(p => (long)p.Offset));
      Assert.Equal(entries.Sum(e => e.Length), pngs.Sum(p => (long)p.Length));
      Assert.True(pngs.Zip(pngs.Skip(1)).All(pair => pair.First.NextOffset <= pair.Second.Offset));
      Assert.True(table.Offset >= pngs[^1].NextOffset);
    }


    /// <summary>
    /// The images of the project are inserted into the record list by the window section, one behind the description
    /// of the window they belong to. Their table is found by the pointer of the preview record instead of by reading
    /// the sequential stream, so it is appended behind the records of that stream; in every file of the fixture corpus
    /// it stands behind the images it lists, so the record list stays in ascending offset order.
    /// </summary>
    [Fact]
    public void ImageTableStandsBehindTheRecordsOfTheSequentialStream()
    {
      var dir = new DirectoryInfo(GetTestFilesDirectory());

      foreach (var file in dir.GetFiles("*.opju", SearchOption.AllDirectories))
      {
        using var stream = file.OpenRead();
        var parser = new OriginOpjuParser();
        var records = parser.ParseIntoRecords(stream);

        Assert.True(records.Zip(records.Skip(1)).All(pair => pair.First.Offset < pair.Second.Offset), file.Name + ": the records are not in ascending offset order.");

        var table = records.OfType<OriginOpjuParser.ImageTableRecord>().SingleOrDefault();
        var pngs = records.OfType<OriginOpjuParser.PngRecord>().ToList();
        if (table is null)
        {
          Assert.Empty(pngs);
          continue;
        }

        Assert.Equal(table.ImageCount, pngs.Count);
        Assert.True(table.Offset >= pngs[^1].NextOffset, file.Name + ": the image table does not stand behind its images.");
      }
    }

    /// <summary>
    /// The four bytes between the image count and the byte count of the entries hold zero in every file of the fixture
    /// corpus, so a project whose image table announces anything else is rejected rather than trusted.
    /// </summary>
    [Fact]
    public void ImageTableWithNonZeroReservedBytesIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var table = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.ImageTableRecord>());

      data[table.Offset + 8] = 0x01;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("reserved", ex.Message);
    }

    /// <summary>
    /// An entry of the image table has to frame a complete PNG image. Breaking the signature of the stored image
    /// therefore invalidates the whole table.
    /// </summary>
    [Fact]
    public void ImageTableEntryThatDoesNotFrameAPngIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var image = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.PngRecord>());

      data[image.Offset] = 0x00;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("does not frame a PNG image", ex.Message);
    }

    /// <summary>
    /// The entries of the image table need not stand in file order, but two entries that name overlapping byte runs
    /// are ambiguous and are rejected.
    /// </summary>
    [Fact]
    public void OverlappingImageTableEntriesAreRejected()
    {
      var data = ReadFixtureBytes("OneWorksheetOneMatrix.opju");
      var records = ParseBytes(data);
      var table = Assert.Single(records.OfType<OriginOpjuParser.ImageTableRecord>());
      var images = records.OfType<OriginOpjuParser.PngRecord>().ToList();
      Assert.Equal(2, images.Count);

      // The second entry is pointed at the first image, so both entries name the same byte run.
      BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(table.Offset + 16 + 16, 8), images[0].Offset);
      BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(table.Offset + 16 + 16 + 8, 8), images[0].Length);

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("overlap", ex.Message);
    }



    /// <summary>
    /// Behind the notes entries stands the entry of the project in the results log, closed by the terminator of the
    /// section and followed by the project tree. Every project of the fixture corpus holds exactly one entry in the
    /// results log with the name ResultsLog and an empty text, and exactly one project tree. The byte count of the tree
    /// announces exactly the byte run up to the image table of the project: in every one of the 212 projects of the
    /// SysVariations folder that holds an image table, the tree ends where the table starts.
    /// </summary>
    [Fact]
    public void EveryProjectHoldsOneResultsLogEntryAndOneProjectTree()
    {
      var dir = new DirectoryInfo(GetTestFilesDirectory());
      var files = dir.GetFiles("*.opju", SearchOption.AllDirectories);

      foreach (var file in files)
      {
        using var stream = file.OpenRead();
        var records = new OriginOpjuParser().ParseIntoRecords(stream).ToList();

        var resultsLog = Assert.Single(records.OfType<OriginOpjuParser.ResultsLogRecord>());
        Assert.Equal("ResultsLog", resultsLog.Name);
        Assert.Equal(string.Empty, resultsLog.Text);

        var terminator = Assert.Single(records.OfType<OriginOpjuParser.NoteSectionTerminatorRecord>());
        Assert.Equal(resultsLog.NextOffset, terminator.Offset);

        var tree = Assert.Single(records.OfType<OriginOpjuParser.ProjectTreeRecord>());
        Assert.Equal(terminator.NextOffset, tree.Offset);
        Assert.True(tree.NextOffset <= file.Length, file.Name + ": the project tree reaches behind the end of the file.");

        // The byte count of the tree counts one byte more than the run behind it, like the length byte of a
        // parent record, and it ends where the image table of the project starts.
        Assert.Equal(tree.DeclaredLength + 1, tree.Length);

        var table = records.OfType<OriginOpjuParser.ImageTableRecord>().SingleOrDefault();
        if (table is not null)
          Assert.Equal(table.Offset, tree.NextOffset);
      }
    }



    /// <summary>
    /// The entry of the results log is the last entry of the section, and it is the only entry whose name is
    /// ResultsLog. An entry with another name is not the entry of the results log, so the section is not closed.
    /// </summary>
    [Fact]
    public void SectionWithoutResultsLogEntryIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var resultsLog = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.ResultsLogRecord>());

      // The name of the entry stands directly behind the payload of its description, which is framed by a single
      // length byte.
      data[resultsLog.Offset + 2 + data[resultsLog.Offset + 1]] = (byte)'X';

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("results log", ex.Message);
    }



    /// <summary>
    /// The byte count of the project tree is only trustworthy together with the marker that introduces the block,
    /// because the count is the only framing of the block.
    /// </summary>
    [Fact]
    public void ProjectTreeWithoutMarkerIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var tree = Assert.Single(ParseBytes(data).OfType<OriginOpjuParser.ProjectTreeRecord>());

      data[tree.Offset + 5] = 0x00;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("marker of the project tree", ex.Message);
    }

    /// <summary>
    /// A worksheet dataset is named book_column, so the two datasets Book1_A and Book1_B of this fixture become the
    /// columns A and B of sheet 1 of the book Book1. The index of a column is the position it was read at.
    /// </summary>
    [Fact]
    public void WorksheetDatasetsBecomeColumnsOfABook()
    {
      var parser = ParseFixture("OneWorksheet.opju");

      var book = Assert.Single(parser.Books);
      Assert.Equal("Book1", book.Name);

      var sheet = Assert.Single(book.Sheets);
      Assert.Equal(1, sheet.Number);
      Assert.Equal(new[] { "A", "B" }, sheet.Columns.Select(c => c.Name));
      Assert.Equal(new[] { "Book1_A", "Book1_B" }, sheet.Columns.Select(c => c.DatasetName));
      Assert.Equal(new[] { 0, 1 }, sheet.Columns.Select(c => c.Index));
      Assert.Equal(new[] { 1, 2 }, sheet.Columns.Select(c => c.ColIndex));
      Assert.All(sheet.Columns, c => Assert.Equal(0, c.Sheet));

      // The number of rows of a column is the number of items of its value block, which is the only count the
      // dataset announces for the column.
      var valueBlocks = ParseFixtureFile("OneWorksheet.opju").OfType<OriginOpjuParser.ValueBlockRecord>().ToList();
      Assert.Equal(valueBlocks.Select(b => (int)b.ItemCount), sheet.Columns.Select(c => c.NumRows));
    }

    /// <summary>
    /// The number behind the at sign of a dataset name selects the sheet of the book, so the datasets Book1_A@2 and
    /// Book1_B@2 are put into the second sheet while Book1_A and Book1_B stay in the first one.
    /// </summary>
    [Fact]
    public void DatasetNameSuffixSelectsTheSheetOfTheBook()
    {
      var parser = ParseFixture("OneWorksheetWithTwoSheets.opju");

      var book = Assert.Single(parser.Books);
      Assert.Equal(new[] { 1, 2 }, book.Sheets.Select(s => s.Number));
      Assert.All(book.Sheets, s => Assert.Equal(new[] { "A", "B" }, s.Columns.Select(c => c.Name)));
      Assert.Equal(new[] { "Book1_A", "Book1_B", "Book1_A@2", "Book1_B@2" }, book.Sheets.SelectMany(s => s.Columns).Select(c => c.DatasetName));
      // The sheet index of a column is zero-based, the sheet number in its dataset name is one-based.
      Assert.Equal(new[] { 0, 0, 1, 1 }, book.Sheets.SelectMany(s => s.Columns).Select(c => c.Sheet));

      // Every sheet numbers its own columns from the left, so the columns of the second sheet start at 0 again.
      Assert.Equal(new[] { 0, 1, 0, 1 }, book.Sheets.SelectMany(s => s.Columns).Select(c => c.Index));
    }

    /// <summary>
    /// The part in front of the underscore is the name of the book, so the datasets of Book1 and Book2 build two
    /// books of the DOM, in the order in which their first dataset occurs in the file.
    /// </summary>
    [Fact]
    public void DatasetsOfDifferentBooksBecomeSeparateBooks()
    {
      var parser = ParseFixture("TwoWorksheets.opju");

      Assert.Equal(new[] { "Book1", "Book2" }, parser.Books.Select(b => b.Name));
      Assert.All(parser.Books, book =>
      {
        var sheet = Assert.Single(book.Sheets);
        Assert.Equal(new[] { "A", "B" }, sheet.Columns.Select(c => c.Name));
      });
    }

    /// <summary>
    /// A dataset whose descriptor announces 0x50 or 0x51 instead of 0x10 holds the cells of a matrix sheet, and its
    /// name is the name of the matrix window instead of the name of a book and a column.
    /// </summary>
    [Fact]
    public void MatrixDatasetsBecomeMatrixWindows()
    {
      var parser = ParseFixture("Matrix2x3OfDifferentTypes.opju");

      Assert.Empty(parser.Books);
      Assert.Equal(new[] { "MDouble", "MReal", "MShort", "MLong", "MChar", "MByte", "MUShort", "MULong", "MComplex" },
          parser.Matrices.Select(m => m.Name));

      Assert.All(parser.Matrices, matrix =>
      {
        var sheet = Assert.Single(matrix.Sheets);
        Assert.Equal(0, sheet.Index);

        var dataset = Assert.Single(matrix.Datasets);
        Assert.Equal(matrix.Name, dataset.DatasetName);
        Assert.Equal(string.Empty, dataset.Name);
      });
    }

    /// <summary>
    /// A project can hold worksheet and matrix datasets at the same time; the descriptor decides which dataset belongs
    /// to the book and which one to the matrix.
    /// </summary>
    [Fact]
    public void WorksheetAndMatrixDatasetsAreSeparated()
    {
      var parser = ParseFixture("OneWorksheetOneMatrix.opju");

      var book = Assert.Single(parser.Books);
      Assert.Equal(new[] { "A", "B", "C" }, book.Sheets[0].Columns.Select(c => c.Name));

      var matrix = Assert.Single(parser.Matrices);
      Assert.Equal("MBook1", matrix.Name);
      Assert.Equal("MBook1", Assert.Single(matrix.Datasets).DatasetName);
    }

    /// <summary>
    /// The second byte of the dataset descriptor announces the kind of the dataset, and nothing else in the dataset
    /// does. A value that is neither 0x10 nor 0x50 or 0x51 leaves the kind of the dataset undecided.
    /// </summary>
    [Fact]
    public void DatasetWithUnknownKindIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var descriptor = ParseBytes(data).OfType<OriginOpjuParser.ParentRecord>()
          .SelectMany(parent => parent.Children)
          .OfType<OriginOpjuParser.TLVRecord>()
          .First(record => record.Payload.Length == 4 && record.Payload.Span[0] == 0xCA && record.Payload.Span[1] == 0x10);

      data[descriptor.Offset + 3] = 0x00;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("unknown dataset kind", ex.Message);
    }

    /// <summary>
    /// The name of a dataset is the only clue to the book, the column and the sheet it belongs to, so a name that is
    /// not printable text cannot be used and is rejected.
    /// </summary>
    [Fact]
    public void DatasetNameWithControlCharacterIsRejected()
    {
      var data = ReadFixtureBytes("OneWorksheet.opju");
      var nameRecord = ParseBytes(data).OfType<OriginOpjuParser.ParentRecord>()
          .SelectMany(parent => parent.Children)
          .OfType<OriginOpjuParser.TLVRecord>()
          .First(record => record.Text == "Book1_A");

      data[nameRecord.Offset + 2] = 0x01;

      var ex = Assert.Throws<InvalidDataException>(() => ParseBytes(data));
      Assert.Contains("control character", ex.Message);
    }




    /// <summary>
    /// The description of a matrix window names the matrix that its datasets already announced, and the marker of the
    /// application confirms that the window is a matrix instead of a worksheet.
    /// </summary>
    [Fact]
    public void MatrixWindowKeepsTheMatrixOfTheDatasets()
    {
      var parser = ParseFixture("Matrix137x179.opju");

      var matrix = Assert.Single(parser.Matrices);
      Assert.Equal("MBook1", matrix.Name);
      Assert.Single(matrix.Datasets);
      Assert.NotEqual(default, matrix.CreationDate);
      Assert.Empty(parser.Graphs);
    }

    /// <summary>Returns the child record of a window description that names the application which wrote the project.</summary>
    static OriginOpjuParser.TLVRecord FindApplicationMarker(byte[] data)
    {
      var applicationName = new byte[] { 0x4F, 0x52, 0x49, 0x47, 0x49, 0x4E };

      return (OriginOpjuParser.TLVRecord)ParseBytes(data).OfType<OriginOpjuParser.WindowRecord>()
          .SelectMany(window => window.Children)
          .First(record => record is OriginOpjuParser.TLVRecord tlv && tlv.Payload.Length >= applicationName.Length &&
              tlv.Payload.Span[^applicationName.Length..].SequenceEqual(applicationName));
    }

    /// <summary>Parses a fixture file and returns the parser, so that a test can inspect the DOM it built.</summary>
    static OriginOpjuParser ParseFixture(string relativePath)
    {
      var file = Path.Combine(GetTestFilesDirectory(), relativePath);
      using var stream = File.OpenRead(file);
      var parser = new OriginOpjuParser();
      parser.ParseIntoRecords(stream);
      Assert.Equal("4.3683", parser.FormatVersion);
      return parser;
    }

    /// <summary>Parses a fixture file and returns its record sequence.</summary>
    /// <param name="relativePath">The fixture path relative to the test-fixture directory.</param>
    /// <returns>The records in the fixture.</returns>
    static IReadOnlyList<OriginOpjuParser.IRecord> ParseFixtureFile(string relativePath)
    {
      var file = Path.Combine(GetTestFilesDirectory(), relativePath);
      using var stream = File.OpenRead(file);
      var parser = new OriginOpjuParser();
      var records = parser.ParseIntoRecords(stream);
      Assert.Equal("4.3683", parser.FormatVersion);
      return records;
    }

    /// <summary>Reads the bytes of a fixture file so that a test can corrupt them before parsing.</summary>
    static byte[] ReadFixtureBytes(string relativePath) => File.ReadAllBytes(Path.Combine(GetTestFilesDirectory(), relativePath));

    /// <summary>Parses project bytes that a test modified.</summary>
    static IReadOnlyList<OriginOpjuParser.IRecord> ParseBytes(byte[] data)
    {
      using var stream = new MemoryStream(data);
      return new OriginOpjuParser().ParseIntoRecords(stream);
    }

    /// <summary>Locates the directory containing the OPJU test fixtures.</summary>
    /// <returns>The path to the versioned fixture directory.</returns>
    static string GetTestFilesDirectory()
    {
      var path = AppDomain.CurrentDomain.BaseDirectory;

      // Search each of the parent directories to find the directory containing a csproj file, which is assumed to be the root of the project.
      while (path != null && !Directory.GetFiles(path, "*.csproj").Any())
      {
        path = Directory.GetParent(path)?.FullName;
      }

      return Path.Combine(path, "Serialization", "Origin", "TestFiles", "4.3683");
    }
  }
}
