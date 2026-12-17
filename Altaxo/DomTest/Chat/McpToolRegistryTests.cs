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
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace Altaxo.Chat
{
  public class McpToolRegistryTests
  {
    [Fact]
    public void RegistryAcceptsNamespacedTools()
    {
      var provider = new TestToolProvider("tests", "tests_echo");
      var registry = new McpToolRegistry(new[] { provider }, EmptyServiceProvider.Instance);

      var tool = Assert.Single(registry.Tools);
      Assert.Equal("tests_echo", tool.ProtocolTool.Name);
    }

    [Fact]
    public void RegistryRejectsDuplicateProviderIds()
    {
      var providers = new[]
      {
        new TestToolProvider("tests", "tests_one"),
        new TestToolProvider("tests", "tests_two")
      };

      Assert.Throws<ArgumentException>(() => new McpToolRegistry(providers, EmptyServiceProvider.Instance));
    }

    [Fact]
    public void RegistryRejectsDuplicateToolNames()
    {
      var provider = new TestToolProvider("tests", "tests_echo", "tests_echo");

      Assert.Throws<ArgumentException>(() => new McpToolRegistry(new[] { provider }, EmptyServiceProvider.Instance));
    }

    [Fact]
    public void RegistryRequiresProviderNamespacedToolNames()
    {
      var provider = new TestToolProvider("tests", "other_echo");

      Assert.Throws<ArgumentException>(() => new McpToolRegistry(new[] { provider }, EmptyServiceProvider.Instance));
    }

    [Fact]
    public void RegistryRejectsToolNamesWithInvalidCharacters()
    {
      var provider = new TestToolProvider("tests", "tests.echo");

      Assert.Throws<ArgumentException>(() => new McpToolRegistry(new[] { provider }, EmptyServiceProvider.Instance));
    }

    [Fact]
    public void RegistryRejectsTooLongToolNames()
    {
      var provider = new TestToolProvider("tests", "tests_" + new string('x', McpToolNames.MaxNameLength));

      Assert.Throws<ArgumentException>(() => new McpToolRegistry(new[] { provider }, EmptyServiceProvider.Instance));
    }

    [Theory]
    [InlineData("tests_echo", true)]
    [InlineData("Tests-Echo-1", true)]
    [InlineData("tests.echo", false)]
    [InlineData("tests echo", false)]
    [InlineData("tests-\u00e4cho", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ToolNameValidity(string? name, bool expected)
    {
      Assert.Equal(expected, McpToolNames.IsValidName(name));
      Assert.False(McpToolNames.IsValidName(new string('a', McpToolNames.MaxNameLength + 1)));
    }

    [Fact]
    public void ToolNamesAreJoinedWithUnderscoreAndSanitized()
    {
      Assert.Equal("altaxo_data_core_add_column_to_table", McpToolNames.Combine("altaxo.data.core", "add_column_to_table"));
      Assert.Equal("altaxo_data_core_", McpToolNames.GetPrefix("altaxo.data.core"));
      Assert.Equal("a_b__c", McpToolNames.Sanitize("a.b  c"));
      Assert.Throws<ArgumentException>(() => McpToolNames.Combine("altaxo.data.core", new string('x', McpToolNames.MaxNameLength)));
    }

    [Fact]
    public void BuiltInToolProvidersContributeClientCompatibleToolNames()
    {
      var providers = new IMcpToolProvider[]
      {
        new AltaxoProjectCoreToolProvider(),
        new AltaxoDataCoreToolProvider(),
        new AltaxoGraphCoreToolProvider(),
        new AltaxoTextCoreToolProvider(),
        new AltaxoFileSystemToolProvider(),
        new AltaxoScriptingToolProvider()
      };

      var registry = new McpToolRegistry(providers, EmptyServiceProvider.Instance);

      Assert.NotEmpty(registry.Tools);
      Assert.Contains(registry.Tools, tool => tool.ProtocolTool.Name == "altaxo_filesystem_core_enumerate_file_system_entries");
      Assert.Contains(registry.Tools, tool => tool.ProtocolTool.Name == "altaxo_filesystem_core_read_file");
      var extensionsTool = Assert.Single(registry.Tools, tool => tool.ProtocolTool.Name == "altaxo_filesystem_core_get_supported_document_extensions");
      Assert.True(extensionsTool.ProtocolTool.Annotations?.ReadOnlyHint);
      Assert.Contains(registry.Tools, tool => tool.ProtocolTool.Name == "altaxo_data_core_add_column_to_table");
      foreach (var tool in registry.Tools)
        Assert.True(McpToolNames.IsValidName(tool.ProtocolTool.Name), $"Tool name '{tool.ProtocolTool.Name}' is not accepted by Mcp clients.");
    }

    [Fact]
    public void SupportedMarkdownExtensionsToolDescribesEveryFeature()
    {
      var method = typeof(AltaxoTextCoreToolProvider).GetMethod("GetSupportedMarkdownExtensions", BindingFlags.Instance | BindingFlags.NonPublic);
      Assert.NotNull(method);

      var json = method!.Invoke(new AltaxoTextCoreToolProvider(), null) as string;
      Assert.False(string.IsNullOrWhiteSpace(json));

      using var parsed = JsonDocument.Parse(json);
      var features = parsed.RootElement.GetProperty("SupportedMarkdownFeatures");

      // ValueTuple's are serialized by System.Text.Json without their element names, which yields empty objects.
      Assert.True(features.GetArrayLength() >= 10, "The list of supported markdown features is unexpectedly short.");
      foreach (var feature in features.EnumerateArray())
      {
        Assert.True(feature.TryGetProperty("Feature", out var name) && !string.IsNullOrWhiteSpace(name.GetString()), $"Feature entry '{feature}' has no feature name.");
        Assert.True(feature.TryGetProperty("Example", out var example) && !string.IsNullOrWhiteSpace(example.GetString()), $"Feature entry '{feature}' has no example.");
        Assert.DoesNotContain("graph//:", example.GetString());
      }

      Assert.Contains(features.EnumerateArray(), feature => feature.GetProperty("Example").GetString()!.Contains("graph://"));
    }

    [Fact]
    public void AddinManifestDefinesMcpPipeName()
    {
      var solutionDirectory = FindSolutionDirectory();
      var manifestPath = Path.Combine(solutionDirectory, "Altaxo", "Dom.Presentation", "AltaxoCore.addin");
      var manifest = XDocument.Load(manifestPath);
      var pipeNamePath = manifest.Root!
        .Elements("Path")
        .Single(element => (string?)element.Attribute("name") == "/Altaxo/Chat/Configuration/PipeName");

      Assert.Equal("Altaxo.Chat", (string?)pipeNamePath.Element("String")?.Attribute("text"));
      var toolsPath = manifest.Root.Elements("Path")
        .Single(element => (string?)element.Attribute("name") == "/Altaxo/Chat/Tools");
      Assert.Contains(toolsPath.Elements("Class"), element =>
        (string?)element.Attribute("class") == "Altaxo.Chat.AltaxoFileSystemToolProvider");
    }

    [Fact]
    public async Task StreamClientCanInitializeListAndInvokeTool()
    {
      var clientToServer = new Pipe();
      var serverToClient = new Pipe();
      var provider = new TestToolProvider("tests", "tests_echo");
      var registry = new McpToolRegistry(new IMcpToolProvider[] { provider, new AltaxoFileSystemToolProvider() }, EmptyServiceProvider.Instance);
      var serverOptions = new McpServerOptions
      {
        ServerInfo = new Implementation { Name = "Altaxo test", Version = "1.0" },
        ToolCollection = new McpServerPrimitiveCollection<McpServerTool>()
      };
      foreach (var tool in registry.Tools)
        serverOptions.ToolCollection.Add(tool);

      var serverTransport = new StreamServerTransport(
        clientToServer.Reader.AsStream(),
        serverToClient.Writer.AsStream(),
        "Altaxo test",
        NullLoggerFactory.Instance);
      await using var server = McpServer.Create(serverTransport, serverOptions, NullLoggerFactory.Instance, EmptyServiceProvider.Instance);
      using var cancellation = new CancellationTokenSource();
      var serverTask = server.RunAsync(cancellation.Token);

      var clientTransport = new StreamClientTransport(
        clientToServer.Writer.AsStream(),
        serverToClient.Reader.AsStream(),
        NullLoggerFactory.Instance);
      try
      {
        await using var client = await McpClient.CreateAsync(clientTransport, null, NullLoggerFactory.Instance, cancellation.Token);
        var tools = await client.ListToolsAsync(cancellationToken: cancellation.Token);
        Assert.Contains(tools, tool => tool.Name == "tests_echo");

        var result = await client.CallToolAsync(
          "tests_echo",
          new Dictionary<string, object?> { ["text"] = "hello from Mcp" },
          cancellationToken: cancellation.Token);

        Assert.Contains("hello from Mcp", JsonSerializer.Serialize(result));

        var extensionsResult = await client.CallToolAsync(
          "altaxo_filesystem_core_get_supported_document_extensions",
          new Dictionary<string, object?>(), cancellationToken: cancellation.Token);
        Assert.NotEqual(true, extensionsResult.IsError);
        Assert.Contains(".docx", JsonSerializer.Serialize(extensionsResult));
        Assert.Contains(".xml", JsonSerializer.Serialize(extensionsResult));

        var filePath = Path.Combine(Path.GetTempPath(), "AltaxoMcpTest-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
          await File.WriteAllTextAsync(filePath, "MCP file content", cancellation.Token);
          var fileResult = await client.CallToolAsync(
            "altaxo_filesystem_core_read_file",
            new Dictionary<string, object?> { ["filePath"] = filePath },
            cancellationToken: cancellation.Token);
          Assert.NotEqual(true, fileResult.IsError);
          Assert.Contains("MCP file content", JsonSerializer.Serialize(fileResult));

          var firstChunk = await client.CallToolAsync(
            "altaxo_filesystem_core_read_file",
            new Dictionary<string, object?> { ["filePath"] = filePath, ["maxCharacters"] = 4 },
            cancellationToken: cancellation.Token);
          Assert.NotEqual(true, firstChunk.IsError);
          using var firstChunkJson = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(firstChunk.Content)).Text!);
          Assert.Equal("MCP ", firstChunkJson.RootElement.GetProperty("Content").GetString());
          var nextOffset = firstChunkJson.RootElement.GetProperty("NextOffset").GetInt32();
          var version = firstChunkJson.RootElement.GetProperty("ContentVersion").GetString();
          var secondChunk = await client.CallToolAsync(
            "altaxo_filesystem_core_read_file",
            new Dictionary<string, object?> { ["filePath"] = filePath, ["offset"] = nextOffset, ["contentVersion"] = version },
            cancellationToken: cancellation.Token);
          Assert.NotEqual(true, secondChunk.IsError);
          using var secondChunkJson = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(secondChunk.Content)).Text!);
          Assert.Equal("file content", secondChunkJson.RootElement.GetProperty("Content").GetString());
          Assert.Equal(JsonValueKind.Null, secondChunkJson.RootElement.GetProperty("NextOffset").ValueKind);

          var invalidSize = await client.CallToolAsync(
            "altaxo_filesystem_core_read_file",
            new Dictionary<string, object?> { ["filePath"] = filePath, ["maxCharacters"] = 4097 },
            cancellationToken: cancellation.Token);
          Assert.True(invalidSize.IsError);

          var errorResult = await client.CallToolAsync(
            "altaxo_filesystem_core_read_file",
            new Dictionary<string, object?> { ["filePath"] = filePath + ".bin" },
            cancellationToken: cancellation.Token);
          Assert.True(errorResult.IsError);
        }
        finally
        {
          File.Delete(filePath);
        }
      }
      finally
      {
        cancellation.Cancel();
        clientToServer.Writer.Complete();
        clientToServer.Reader.Complete();
        serverToClient.Writer.Complete();
        serverToClient.Reader.Complete();
        try
        {
          await serverTask;
        }
        catch (OperationCanceledException)
        {
        }
      }
    }

    private static string FindSolutionDirectory()
    {
      var directory = new DirectoryInfo(AppContext.BaseDirectory);
      while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Altaxo.slnx")))
        directory = directory.Parent;

      return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Altaxo.slnx.");
    }

    private sealed class TestToolProvider : IMcpToolProvider
    {
      private readonly IReadOnlyList<McpServerTool> _tools;

      public TestToolProvider(string id, params string[] toolNames)
      {
        Id = id;
        _tools = toolNames.Select(name => McpServerTool.Create(
          typeof(TestToolProvider).GetMethod(nameof(Echo), BindingFlags.Instance | BindingFlags.NonPublic)!,
          _ => this,
          new McpServerToolCreateOptions { Name = name, Description = "Echoes the supplied text." })).ToArray();
      }

      public string Id { get; }

      public IReadOnlyList<McpServerTool> CreateTools(IServiceProvider services) => _tools;

      private string Echo(string text) => text;
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
      public static EmptyServiceProvider Instance { get; } = new EmptyServiceProvider();

      public object? GetService(Type serviceType) => null;
    }
  }
}
