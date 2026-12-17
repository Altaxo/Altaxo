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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.DataIngestion;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Altaxo.Chat
{
  internal sealed class OfficePdfReader : IngestionDocumentReader
  {
    internal const string PdfMediaType = "application/pdf";
    internal const string DocMediaType = "application/msword";
    internal const string DocxMediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    internal const string PptxMediaType = "application/vnd.openxmlformats-officedocument.presentationml.presentation";

    public override async Task<IngestionDocument> ReadAsync(Stream source, string identifier, string mediaType, CancellationToken cancellationToken = default)
    {
      ArgumentNullException.ThrowIfNull(source);
      ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
      if (mediaType is not (PdfMediaType or DocMediaType or DocxMediaType or PptxMediaType))
        throw new NotSupportedException($"Unsupported media type '{mediaType}'.");

      using var stream = new MemoryStream();
      await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
      stream.Position = 0;
      cancellationToken.ThrowIfCancellationRequested();
      var document = new IngestionDocument(identifier);
      switch (mediaType)
      {
        case PdfMediaType:
          ReadPdf(stream, document, cancellationToken);
          break;
        case DocMediaType:
          ReadDoc(stream, document, cancellationToken);
          break;
        case DocxMediaType:
          ReadDocx(stream, document, cancellationToken);
          break;
        case PptxMediaType:
          ReadPptx(stream, document, cancellationToken);
          break;
      }
      return document;
    }

    private static void ReadPdf(Stream stream, IngestionDocument document, CancellationToken cancellationToken)
    {
      using var pdf = PdfDocument.Open(stream);
      foreach (var page in pdf.GetPages())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var text = ContentOrderTextExtractor.GetText(page);
        Add(document, IsGarbledText(text) ? UnreadableTextNote : text, page.Number);
      }
    }

    /// <summary>
    /// Note that is returned instead of the extracted text when a page's text is dominated by
    /// unmapped glyph codes, which happens for PDFs that embed subset fonts without a ToUnicode mapping.
    /// </summary>
    private const string UnreadableTextNote =
      "[Note: The text of this page could not be extracted reliably. This PDF appears to embed subset fonts without a ToUnicode mapping, " +
      "so its text is stored as unmapped glyph codes rather than readable characters. To read this content, provide a PDF with proper text " +
      "encoding, or extract it with an OCR-based tool.]";

    /// <summary>
    /// Determines whether the extracted text is dominated by characters that never occur in legitimate
    /// document text (C0/C1 control characters and the Unicode replacement character). Such text is the
    /// typical result of reading subset fonts that lack a ToUnicode mapping, where raw glyph codes are
    /// emitted instead of real characters.
    /// </summary>
    /// <param name="text">The text extracted from a single page.</param>
    /// <returns><see langword="true"/> if the text is mostly non-text control characters; otherwise <see langword="false"/>.</returns>
    private static bool IsGarbledText(string text)
    {
      if (string.IsNullOrWhiteSpace(text))
        return false;

      var suspicious = 0;
      foreach (var c in text)
      {
        if (c < ' ' && c is not ('\t' or '\n' or '\r'))
          ++suspicious;
        else if (c is >= '\u0080' and <= '\u009F')
          ++suspicious;
        else if (c == '\uFFFD')
          ++suspicious;
      }

      return (double)suspicious / text.Length > 0.2;
    }

    /// <summary>
    /// Reads a Word 97-2003 binary document (.doc). The document is converted to DOCX with the
    /// DocSharp library into a temporary file, which is then read with the same code path as
    /// native DOCX files and deleted afterwards.
    /// </summary>
    /// <remarks>
    /// The DocSharp converter is not fully reliable for all binary documents; some malformed
    /// documents may cause exceptions during conversion.
    /// </remarks>
    /// <param name="stream">The stream with the binary .doc content.</param>
    /// <param name="document">The document to which the extracted text is added.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    private static void ReadDoc(Stream stream, IngestionDocument document, CancellationToken cancellationToken)
    {
      var tempDocxPath = Path.Combine(Path.GetTempPath(), $"altaxo-doc-conversion-{Guid.NewGuid():N}.docx");
      try
      {
        cancellationToken.ThrowIfCancellationRequested();
        using (var reader = new DocSharp.Binary.StructuredStorage.Reader.StructuredStorageReader(stream))
        {
          var doc = new DocSharp.Binary.DocFileFormat.WordDocument(reader);
          using var docx = DocSharp.Binary.OpenXmlLib.WordprocessingML.WordprocessingDocument.Create(
            tempDocxPath, DocSharp.Binary.OpenXmlLib.WordprocessingDocumentType.Document);
          DocSharp.Binary.WordprocessingMLMapping.Converter.Convert(doc, docx);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var converted = File.Open(tempDocxPath, FileMode.Open, FileAccess.Read, FileShare.Delete);
        ReadDocx(converted, document, cancellationToken);
      }
      finally
      {
        try { File.Delete(tempDocxPath); }
        catch (IOException) { }
      }
    }

    private static void ReadDocx(Stream stream, IngestionDocument document, CancellationToken cancellationToken)
    {
      using var word = WordprocessingDocument.Open(stream, false);
      var body = word.MainDocumentPart?.Document?.Body
        ?? throw new InvalidDataException("The Word document has no document body.");
      var text = new StringBuilder();
      foreach (var element in body.ChildElements)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (element is W.Paragraph paragraph)
          text.AppendLine(paragraph.InnerText).AppendLine();
        else if (element is W.Table table)
        {
          foreach (var row in table.Elements<W.TableRow>())
          {
            cancellationToken.ThrowIfCancellationRequested();
            text.AppendLine(string.Join(" | ", row.Elements<W.TableCell>().Select(cell => cell.InnerText)));
          }
          text.AppendLine();
        }
      }
      Add(document, text.ToString(), null);
    }

    private static void ReadPptx(Stream stream, IngestionDocument document, CancellationToken cancellationToken)
    {
      using var presentation = PresentationDocument.Open(stream, false);
      var part = presentation.PresentationPart
        ?? throw new InvalidDataException("The presentation has no presentation part.");
      var root = part.Presentation
        ?? throw new InvalidDataException("The presentation has no presentation document.");
      var slideIds = root.SlideIdList?.Elements<P.SlideId>();
      if (slideIds is null)
        return;

      var number = 0;
      foreach (var id in slideIds)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var relationshipId = id.RelationshipId?.Value
          ?? throw new InvalidDataException("A presentation slide has no relationship ID.");
        var slide = part.GetPartById(relationshipId) as SlidePart
          ?? throw new InvalidDataException("A presentation slide relationship does not refer to a slide.");
        var lines = slide.Slide?.Descendants<A.Paragraph>().Select(paragraph => paragraph.InnerText) ?? Enumerable.Empty<string>();
        var notes = slide.NotesSlidePart?.NotesSlide?.Descendants<A.Paragraph>().Select(paragraph => paragraph.InnerText) ?? Enumerable.Empty<string>();
        Add(document, string.Join("\n", lines.Concat(notes)), ++number);
      }
    }

    private static void Add(IngestionDocument document, string text, int? page)
    {
      if (string.IsNullOrWhiteSpace(text))
        return;
      var section = new IngestionDocumentSection();
      section.Elements.Add(new IngestionDocumentParagraph(text) { PageNumber = page });
      document.Sections.Add(section);
    }
  }
}
