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
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Altaxo.Chat
{
  public class AltaxoFileSystemToolProviderTests : IDisposable
  {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AltaxoFileSystemToolTests-" + Guid.NewGuid().ToString("N"));
    private readonly AltaxoFileSystemToolProvider _provider = new();

    public AltaxoFileSystemToolProviderTests()
    {
      Directory.CreateDirectory(_directory);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Enumerate(string pattern, bool recursive)
    {
      var method = typeof(AltaxoFileSystemToolProvider).GetMethod("EnumerateFileSystemEntries", BindingFlags.NonPublic | BindingFlags.Instance)!;
      return (string)method.Invoke(_provider, new object[] { _directory, pattern, recursive })!;
    }

    private Task<string> Read(string path, CancellationToken cancellationToken = default, int offset = 0, int maxCharacters = 2048, string? contentVersion = null)
    {
      var method = typeof(AltaxoFileSystemToolProvider).GetMethod("ReadFile", BindingFlags.NonPublic | BindingFlags.Instance)!;
      return (Task<string>)method.Invoke(_provider, new object?[] { path, offset, maxCharacters, contentVersion, cancellationToken })!;
    }

    [Fact]
    public void EnumeratesEntriesAndFiltersRecursivelyWithoutFilteringTraversal()
    {
      var nested = Directory.CreateDirectory(Path.Combine(_directory, "nested"));
      var rootFile = Path.Combine(_directory, "root.txt");
      var nestedFile = Path.Combine(nested.FullName, "nested.txt");
      File.WriteAllText(rootFile, "root");
      File.WriteAllText(nestedFile, "nested");
      File.WriteAllText(Path.Combine(nested.FullName, "other.csv"), "other");

      using var topLevel = JsonDocument.Parse(Enumerate("*", false));
      var topEntries = topLevel.RootElement.GetProperty("Entries").EnumerateArray().ToArray();
      Assert.Equal(2, topEntries.Length);
      var directory = Assert.Single(topEntries, entry => entry.GetProperty("Path").GetString() == nested.FullName);
      Assert.True(directory.GetProperty("IsDirectory").GetBoolean());
      var file = Assert.Single(topEntries, entry => entry.GetProperty("Path").GetString() == rootFile);
      Assert.False(file.GetProperty("IsDirectory").GetBoolean());
      Assert.Equal(File.GetCreationTimeUtc(rootFile), file.GetProperty("CreationTimeUtc").GetDateTime());
      Assert.Equal(File.GetLastWriteTimeUtc(rootFile), file.GetProperty("LastWriteTimeUtc").GetDateTime());
      Assert.Equal(File.GetAttributes(rootFile).ToString(), file.GetProperty("Attributes").GetString());

      using var filtered = JsonDocument.Parse(Enumerate("*.txt", true));
      var paths = filtered.RootElement.GetProperty("Entries").EnumerateArray().Select(entry => entry.GetProperty("Path").GetString()).ToArray();
      Assert.Equal(2, paths.Length);
      Assert.Contains(rootFile, paths);
      Assert.Contains(nestedFile, paths);
    }

    [Fact]
    public void ListsSupportedDocumentExtensions()
    {
      var method = typeof(AltaxoFileSystemToolProvider).GetMethod("GetSupportedDocumentExtensions", BindingFlags.NonPublic | BindingFlags.Instance)!;
      using var result = JsonDocument.Parse((string)method.Invoke(_provider, null)!);
      var extensions = result.RootElement.GetProperty("Extensions").EnumerateArray().Select(value => value.GetString()).ToArray();
      Assert.Equal(new[] { ".csv", ".docx", ".json", ".md", ".pdf", ".pptx", ".txt", ".xml", ".yaml", ".yml" }, extensions);
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".CSV")]
    [InlineData(".md")]
    [InlineData(".json")]
    [InlineData(".xml")]
    [InlineData(".yaml")]
    [InlineData(".yml")]
    public async Task ReadsSupportedTextFormatsWithoutChangingContent(string extension)
    {
      var path = Path.Combine(_directory, "test" + extension);
      const string content = "Hello \u03a9\r\nSecond line\n";
      await File.WriteAllTextAsync(path, content);

      using var result = JsonDocument.Parse(await Read(path));
      Assert.Equal(content, result.RootElement.GetProperty("Content").GetString());
      Assert.Equal("text", result.RootElement.GetProperty("Format").GetString());
    }

    [Fact]
    public async Task ReadsBoundedChunksWithoutSplittingUnicodeAndDetectsChanges()
    {
      var path = Path.Combine(_directory, "large.txt");
      var original = new string('a', 2047) + "\U0001F600" + new string('b', 5000);
      await File.WriteAllTextAsync(path, original);
      var reconstructed = new StringBuilder();
      var offset = 0;
      string? version = null;
      var chunks = 0;
      do
      {
        using var result = JsonDocument.Parse(await Read(path, offset: offset, contentVersion: version));
        var root = result.RootElement;
        var chunk = root.GetProperty("Content").GetString()!;
        Assert.InRange(chunk.Length, 1, 2048);
        Assert.False(char.IsHighSurrogate(chunk[chunk.Length - 1]));
        Assert.Equal(offset, root.GetProperty("Offset").GetInt32());
        Assert.Equal(original.Length, root.GetProperty("TotalCharacters").GetInt32());
        var responseVersion = root.GetProperty("ContentVersion").GetString();
        if (version is not null)
          Assert.Equal(version, responseVersion);
        version = responseVersion;
        reconstructed.Append(chunk);
        var next = root.GetProperty("NextOffset");
        if (next.ValueKind == JsonValueKind.Null)
          break;
        Assert.Equal(offset + chunk.Length, next.GetInt32());
        offset = next.GetInt32();
        ++chunks;
      } while (true);
      Assert.True(chunks > 1);
      Assert.Equal(original, reconstructed.ToString());

      await Assert.ThrowsAsync<ArgumentException>(() => Read(path, offset: 1));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read(path, offset: 2048, contentVersion: version));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read(path, offset: original.Length + 1, contentVersion: version));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read(path, maxCharacters: 4097));
      await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Read(path, maxCharacters: 1));
      await File.WriteAllTextAsync(path, "changed");
      await Assert.ThrowsAsync<InvalidOperationException>(() => Read(path, offset: 1, contentVersion: version));
    }

    [Fact]
    public async Task EmptyFileHasNoContinuation()
    {
      var path = Path.Combine(_directory, "empty.txt");
      await File.WriteAllTextAsync(path, string.Empty);
      using var result = JsonDocument.Parse(await Read(path));
      Assert.Equal(string.Empty, result.RootElement.GetProperty("Content").GetString());
      Assert.Equal(0, result.RootElement.GetProperty("TotalCharacters").GetInt32());
      Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("NextOffset").ValueKind);
    }

    [Fact]
    public async Task ReadReportsUnsupportedAndMissingFilesAndCancellation()
    {
      await Assert.ThrowsAsync<NotSupportedException>(() => Read(Path.Combine(_directory, "file.bin")));
      await Assert.ThrowsAsync<FileNotFoundException>(() => Read(Path.Combine(_directory, "missing.txt")));
      var path = Path.Combine(_directory, "test.txt");
      await File.WriteAllTextAsync(path, "content");
      using var cancellation = new CancellationTokenSource();
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(path, cancellation.Token));
    }

    [Fact]
    public void EnumerationReportsInvalidPatternsAndMissingDirectories()
    {
      var invalidPattern = Assert.Throws<TargetInvocationException>(() => Enumerate("nested/*.txt", true));
      Assert.IsType<ArgumentException>(invalidPattern.InnerException);
      Directory.Delete(_directory);
      try
      {
        var missing = Assert.Throws<TargetInvocationException>(() => Enumerate("*", false));
        Assert.IsType<DirectoryNotFoundException>(missing.InnerException);
      }
      finally
      {
        Directory.CreateDirectory(_directory);
      }
    }
  }
}
