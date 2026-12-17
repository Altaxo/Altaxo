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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.DataIngestion;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Altaxo.Chat
{
  public class OfficePdfReaderTests : IDisposable
  {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AltaxoOfficePdfTests-" + Guid.NewGuid().ToString("N"));

    public OfficePdfReaderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static async Task<string> Read(string path, CancellationToken cancellationToken = default)
    {
      var method = typeof(AltaxoFileSystemToolProvider).GetMethod("ReadFile", BindingFlags.NonPublic | BindingFlags.Instance)!;
      var task = (Task<string>)method.Invoke(new AltaxoFileSystemToolProvider(), new object?[] { path, 0, 2048, null, cancellationToken })!;
      using var result = JsonDocument.Parse(await task);
      Assert.Equal("markdown", result.RootElement.GetProperty("Format").GetString());
      return result.RootElement.GetProperty("Content").GetString()!;
    }

    [Fact]
    public async Task ReadsWordParagraphsAndTablesInOrder()
    {
      var path = Path.Combine(_directory, "test.docx");
      using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
      {
        var main = document.AddMainDocumentPart();
        main.Document = new W.Document(new W.Body(
          new W.Paragraph(new W.Run(new W.Text("Before table"))),
          new W.Table(new W.TableRow(
            new W.TableCell(new W.Paragraph(new W.Run(new W.Text("First cell")))),
            new W.TableCell(new W.Paragraph(new W.Run(new W.Text("Second cell")))))),
          new W.Paragraph(new W.Run(new W.Text("After table")))));
      }

      var text = await Read(path);
      Assert.Contains("First cell | Second cell", text);
      Assert.True(text.IndexOf("Before table", StringComparison.Ordinal) < text.IndexOf("First cell", StringComparison.Ordinal));
      Assert.True(text.IndexOf("Second cell", StringComparison.Ordinal) < text.IndexOf("After table", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadsSlidesInPresentationOrderIncludingNotes()
    {
      var path = Path.Combine(_directory, "test.pptx");
      using (var document = PresentationDocument.Create(path, PresentationDocumentType.Presentation))
      {
        var main = document.AddPresentationPart();
        var second = main.AddNewPart<SlidePart>();
        second.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
          new P.Shape(new P.TextBody(new A.Paragraph(new A.Run(new A.Text("Second slide"))))))));
        var first = main.AddNewPart<SlidePart>();
        first.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
          new P.Shape(new P.TextBody(new A.Paragraph(new A.Run(new A.Text("First slide"))))))));
        var notes = first.AddNewPart<NotesSlidePart>();
        notes.NotesSlide = new P.NotesSlide(new P.CommonSlideData(new P.ShapeTree(
          new P.Shape(new P.TextBody(new A.Paragraph(new A.Run(new A.Text("Speaker note"))))))));
        main.Presentation = new P.Presentation(new P.SlideIdList(
          new P.SlideId { Id = 256U, RelationshipId = main.GetIdOfPart(first) },
          new P.SlideId { Id = 257U, RelationshipId = main.GetIdOfPart(second) }));
      }

      var text = await Read(path);
      Assert.Contains("First slide", text);
      Assert.Contains("Speaker note", text);
      Assert.Contains("Second slide", text);
      Assert.True(text.IndexOf("First slide", StringComparison.Ordinal) < text.IndexOf("Speaker note", StringComparison.Ordinal));
      Assert.True(text.IndexOf("Speaker note", StringComparison.Ordinal) < text.IndexOf("Second slide", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadsPdfPagesInOrder()
    {
      var path = Path.Combine(_directory, "test.pdf");
      var builder = new PdfDocumentBuilder();
      var font = builder.AddStandard14Font(Standard14Font.Helvetica);
      builder.AddPage(PageSize.A4).AddText("First PDF page", 12, new PdfPoint(25, 700), font);
      builder.AddPage(PageSize.A4).AddText("Second PDF page", 12, new PdfPoint(25, 700), font);
      await File.WriteAllBytesAsync(path, builder.Build());

      var text = await Read(path);
      Assert.Contains("First PDF page", text);
      Assert.Contains("Second PDF page", text);
      Assert.True(text.IndexOf("First PDF page", StringComparison.Ordinal) < text.IndexOf("Second PDF page", StringComparison.Ordinal));

      var method = typeof(AltaxoFileSystemToolProvider).GetMethod("ReadFile", BindingFlags.NonPublic | BindingFlags.Instance)!;
      var firstTask = (Task<string>)method.Invoke(new AltaxoFileSystemToolProvider(), new object?[] { path, 0, 8, null, CancellationToken.None })!;
      using var first = JsonDocument.Parse(await firstTask);
      var firstContent = first.RootElement.GetProperty("Content").GetString()!;
      var nextOffset = first.RootElement.GetProperty("NextOffset").GetInt32();
      var version = first.RootElement.GetProperty("ContentVersion").GetString();
      var secondTask = (Task<string>)method.Invoke(new AltaxoFileSystemToolProvider(), new object?[] { path, nextOffset, 4096, version, CancellationToken.None })!;
      using var second = JsonDocument.Parse(await secondTask);
      Assert.Equal(text, firstContent + second.RootElement.GetProperty("Content").GetString());
      Assert.Equal(JsonValueKind.Null, second.RootElement.GetProperty("NextOffset").ValueKind);

      var readerType = typeof(AltaxoFileSystemToolProvider).Assembly.GetType("Altaxo.Chat.OfficePdfReader")!;
      var reader = (IngestionDocumentReader)Activator.CreateInstance(readerType, nonPublic: true)!;
      using var source = new NonSeekableStream(await File.ReadAllBytesAsync(path));
      var document = await reader.ReadAsync(source, "pdf-test", "application/pdf");
      var elements = document.EnumerateContent().ToArray();
      Assert.Equal("pdf-test", document.Identifier);
      Assert.Equal(new int?[] { 1, 2 }, elements.Select(element => element.PageNumber));
      Assert.Contains("First PDF page", elements[0].GetMarkdown());
      Assert.Contains("Second PDF page", elements[1].GetMarkdown());
      Assert.True(source.CanRead);
      await Assert.ThrowsAsync<NotSupportedException>(() => reader.ReadAsync(source, "pdf-test", "application/unknown"));
    }

    [Fact]
    public void GarbledTextIsDetectedByControlCharacterShare()
    {
      var readerType = typeof(AltaxoFileSystemToolProvider).Assembly.GetType("Altaxo.Chat.OfficePdfReader")!;
      var method = readerType.GetMethod("IsGarbledText", BindingFlags.NonPublic | BindingFlags.Static)!;
      bool IsGarbled(string text) => (bool)method.Invoke(null, new object[] { text })!;

      // Legitimate text and whitespace are never flagged.
      Assert.False(IsGarbled("First PDF page"));
      Assert.False(IsGarbled(""));
      Assert.False(IsGarbled("   "));
      Assert.False(IsGarbled("Line1\r\nLine2\tTabbed"));
      Assert.False(IsGarbled(new string('\u0010', 19) + new string('a', 81))); // 19% control characters

      // Text dominated by control characters or replacement characters is flagged.
      Assert.True(IsGarbled(new string('\u0010', 21) + new string('a', 79))); // 21% control characters
      Assert.True(IsGarbled("\u0010\u0011\u0012\u0013\u0014"));
      Assert.True(IsGarbled("\u0080\u0081\u0082\u0083"));
      Assert.True(IsGarbled("\uFFFD\uFFFD\uFFFD\uFFFD"));
    }

    private sealed class NonSeekableStream : MemoryStream
    {
      public NonSeekableStream(byte[] bytes) : base(bytes) { }
      public override bool CanSeek => false;
      public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(".docx")]
    [InlineData(".pptx")]
    [InlineData(".pdf")]
    public async Task InvalidDocumentsAndCancellationAreReported(string extension)
    {
      var path = Path.Combine(_directory, "invalid" + extension);
      await File.WriteAllTextAsync(path, "not a document");
      await Assert.ThrowsAnyAsync<Exception>(() => Read(path));
      using var cancellation = new CancellationTokenSource();
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(path, cancellation.Token));
    }
  }
}
