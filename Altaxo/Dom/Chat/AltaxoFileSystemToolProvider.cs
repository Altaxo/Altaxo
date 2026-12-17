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
using System.ComponentModel;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Altaxo.Chat
{
  /// <summary>
  /// Provides read-only file system enumeration and file content tools.
  /// </summary>
  /// <remarks>
  /// These tools can read files accessible to the Altaxo process. DOC, DOCX, PPTX and PDF extraction
  /// provides text rather than a faithful rendering of the original document. Image files (PNG, JPEG,
  /// GIF, WebP) are attached to the conversation as image content rather than returned as text.
  /// Each tool provider must be loaded via the .addin file of Altaxo.
  /// </remarks>
  public sealed class AltaxoFileSystemToolProvider : AltaxoToolProviderBase
  {
    internal static readonly IReadOnlyDictionary<string, string?> SupportedFileTypes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
      [".addin"] = null, // Altaxo's configuration file
      [".cfg"] = null, // Configuration file
      [".conf"] = null, // Configuration file
      [".csv"] = null, // Comma-separated values
      [".dat"] = null, // Generic data file
      [".dump"] = null, // Generic dump file
      [".htm"] = null, // HTML document
      [".html"] = null, // HTML document
      [".ini"] = null, // Initialization/configuration file
      [".json"] = null, // JSON document
      [".log"] = null, // Log file
      [".markdown"] = null, // Markdown document
      [".md"] = null, // Markdown document
      [".properties"] = null, // Java-style properties file
      [".rst"] = null, // reStructuredText document
      [".sql"] = null, // SQL script
      [".toml"] = null, // TOML configuration file
      [".tsv"] = null, // Tab-separated values
      [".txt"] = null, // Plain text file
      [".xml"] = null, // XML document
      [".yaml"] = null, // YAML document
      [".yml"] = null, // YAML document
      [".doc"] = OfficePdfReader.DocMediaType, // Word document (text extraction)
      [".docx"] = OfficePdfReader.DocxMediaType, // Word document (text extraction)
      [".pptx"] = OfficePdfReader.PptxMediaType, // PowerPoint presentation (text extraction)
      [".pdf"] = OfficePdfReader.PdfMediaType // PDF document (text extraction)
    };

    /// <inheritdoc/>
    public override string Id => "altaxo.filesystem.core";

    [Description("Lists files and directories with their full paths, UTC creation and modification times, and attributes. Recursive enumeration does not follow directory links."), ReadOnly(true)]
    private string EnumerateFileSystemEntries(
      [Description("Path of the directory to enumerate.")] string directoryPath,
      [Description("Optional name pattern using * and ?; applies to both files and directories, not to the directories traversed.")] string searchPattern = "*",
      [Description("Whether to enumerate subdirectories recursively.")] bool recursive = false)
    {
      ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
      ArgumentException.ThrowIfNullOrWhiteSpace(searchPattern);
      if (searchPattern.IndexOfAny(new[] { '/', '\\' }) >= 0)
        throw new ArgumentException("The search pattern must be a name, not a path.", nameof(searchPattern));

      var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true };
      var pending = new Stack<DirectoryInfo>();
      var entries = new List<object>();
      pending.Push(new DirectoryInfo(directoryPath));
      while (pending.Count > 0)
      {
        foreach (var entry in pending.Pop().EnumerateFileSystemInfos("*", options))
        {
          var attributes = entry.Attributes;
          if (recursive && entry is DirectoryInfo directory && (attributes & FileAttributes.ReparsePoint) == 0)
            pending.Push(directory);

          if (FileSystemName.MatchesSimpleExpression(searchPattern, entry.Name, OperatingSystem.IsWindows()))
          {
            entries.Add(new
            {
              Path = entry.FullName,
              IsDirectory = (attributes & FileAttributes.Directory) != 0,
              CreationTimeUtc = entry.CreationTimeUtc,
              LastWriteTimeUtc = entry.LastWriteTimeUtc,
              Attributes = attributes.ToString()
            });
          }
        }
      }

      return JsonSerializer.Serialize(new { Entries = entries });
    }

    [Description("Lists the file extensions supported by the file content reader. Extension matching is case-insensitive."), ReadOnly(true)]
    private string GetSupportedDocumentExtensions()
    {
      return JsonSerializer.Serialize(new { Extensions = SupportedFileTypes.Keys.OrderBy(extension => extension, StringComparer.Ordinal) });
    }

    [Description("Reads a bounded chunk of a text, CSV, Markdown, JSON, XML, YAML, DOC, DOCX, PPTX or PDF file. PPTX speaker notes are included. If NextOffset is not null, request another chunk using that offset and the returned ContentVersion. Older chunks are evicted from the model context as the conversation grows, so summarize each chunk in your reply before reading the next one."), ReadOnly(true)]
    private async Task<string> ReadFile(
      [Description("Path of the file to read.")] string filePath,
      [Description("Zero-based UTF-16 character offset; use NextOffset from the previous response.")] int offset = 0,
      [Description("Maximum UTF-16 characters in this response, from 2 to 32768. This is not a token count.")] int maxCharacters = 2048,
      [Description("ContentVersion from the first response; required when offset is greater than zero.")] string? contentVersion = null,
      CancellationToken cancellationToken = default)
    {
      ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
      ArgumentOutOfRangeException.ThrowIfNegative(offset);
      if (maxCharacters < 2 || maxCharacters > 32768)
        throw new ArgumentOutOfRangeException(nameof(maxCharacters), "Chunk size must be between 2 and 32768 UTF-16 characters.");
      if (offset > 0 && string.IsNullOrEmpty(contentVersion))
        throw new ArgumentException("ContentVersion is required when continuing a file read.", nameof(contentVersion));
      var extension = Path.GetExtension(filePath);
      if (!SupportedFileTypes.TryGetValue(extension, out var mediaType))
        throw new NotSupportedException($"Reading files with extension '{extension.ToLowerInvariant()}' is not supported.");

      string content;
      string format;
      if (mediaType is null)
      {
        content = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        format = "text";
      }
      else
      {
        using var stream = File.OpenRead(filePath);
        var document = await new OfficePdfReader().ReadAsync(stream, filePath, mediaType, cancellationToken).ConfigureAwait(false);
        content = string.Join("\n\n", document.Sections.Select(section => section.GetMarkdown()));
        format = "markdown";
      }

      cancellationToken.ThrowIfCancellationRequested();
      var version = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(content)));
      if (contentVersion is not null && !string.Equals(contentVersion, version, StringComparison.Ordinal))
        throw new InvalidOperationException("The file content changed since the previous read; restart at offset zero.");
      if (offset > content.Length || (offset > 0 && offset < content.Length && char.IsHighSurrogate(content[offset - 1]) && char.IsLowSurrogate(content[offset])))
        throw new ArgumentOutOfRangeException(nameof(offset), "Offset is outside the content or splits a Unicode character.");

      var end = offset + Math.Min(maxCharacters, content.Length - offset);
      if (end < content.Length && char.IsHighSurrogate(content[end - 1]) && char.IsLowSurrogate(content[end]))
        --end;
      var nextOffset = end < content.Length ? (int?)end : null;
      return JsonSerializer.Serialize(new { Content = content.Substring(offset, end - offset), Format = format, Offset = offset, NextOffset = nextOffset, TotalCharacters = content.Length, ContentVersion = version });
    }

    /// <summary>
    /// The maximum size of an image file that can be attached to the conversation, in bytes.
    /// </summary>
    private const long MaximumImageSizeInBytes = 8 * 1024 * 1024;

    [Description("Attaches an image file (PNG, JPEG, GIF or WebP, up to 8 MB) to the conversation so that the model can see it. The image is not returned as text; the response only contains metadata, and the image itself is injected into the conversation as an image attachment. Use this tool to let the model inspect images stored on disk."), ReadOnly(true)]
    private string ReadImageFile(
      [Description("Path of the image file to attach.")] string filePath)
    {
      ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
      var extension = Path.GetExtension(filePath);
      var mediaType = ChatImageAttachment.GetMediaType(extension);
      if (mediaType is null)
        throw new NotSupportedException($"Attaching images with extension '{extension.ToLowerInvariant()}' is not supported. Supported extensions are .png, .jpg, .jpeg, .gif and .webp.");

      var fileInfo = new FileInfo(filePath);
      if (!fileInfo.Exists)
        throw new FileNotFoundException("The image file does not exist.", filePath);
      if (fileInfo.Length > MaximumImageSizeInBytes)
        throw new IOException($"The image file exceeds the maximum size of {MaximumImageSizeInBytes / (1024 * 1024)} MB.");

      return JsonSerializer.Serialize(new { ImageAttachment = new { Path = fileInfo.FullName, MediaType = mediaType, SizeBytes = fileInfo.Length } });
    }
  }
}
