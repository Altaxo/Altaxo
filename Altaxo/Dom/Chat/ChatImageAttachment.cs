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
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altaxo.Chat
{
  /// <summary>
  /// Implements the image attachment convention between the file system tool provider and the chat sessions.
  /// </summary>
  /// <remarks>
  /// LLM endpoints do not accept images in tool result messages, so the ReadImageFile tool does not return
  /// image bytes. Instead, it returns a small JSON object with an ImageAttachment property that contains the
  /// path, media type and size of the image. The chat session detects this marker in the tool result, reads
  /// the image file, and injects it as a user message with image content, which is the only protocol-valid
  /// way to make the image visible to the model.
  /// </remarks>
  internal static class ChatImageAttachment
  {
    /// <summary>
    /// Maps a file extension to the media type used for image attachments.
    /// </summary>
    /// <param name="extension">The file extension, with or without leading dot.</param>
    /// <returns>The media type, or <see langword="null"/> if the extension is not a supported image format.</returns>
    public static string? GetMediaType(string extension) => extension.TrimStart('.').ToLowerInvariant() switch
    {
      "png" => "image/png",
      "jpg" or "jpeg" => "image/jpeg",
      "gif" => "image/gif",
      "webp" => "image/webp",
      _ => null
    };

    /// <summary>
    /// Appends the image attachment user message for a tool result that carries the image attachment marker.
    /// If the tool result is not an image attachment, nothing is appended. If the image file cannot be read,
    /// a user message with the error is appended instead.
    /// </summary>
    /// <param name="conversation">The conversation to append to.</param>
    /// <param name="toolMessage">The tool result message that was added to the conversation.</param>
    /// <param name="buildUserMessage">Builds the service-specific user message from the media type and the base64-encoded image data.</param>
    public static void AppendImageAttachment(List<JsonObject> conversation, JsonObject toolMessage, Func<string, string, JsonObject> buildUserMessage)
    {
      if (!TryParseToolMessage(toolMessage, out var imagePath, out var mediaType))
        return;

      try
      {
        conversation.Add(buildUserMessage(mediaType, ReadImageAsBase64(imagePath)));
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
      {
        conversation.Add(new JsonObject
        {
          ["role"] = "user",
          ["content"] = $"[The image '{imagePath}' could not be attached: {ex.Message}]"
        });
      }
    }

    /// <summary>
    /// Tries to detect the image attachment marker in a serialized tool result message.
    /// </summary>
    /// <param name="toolMessage">The tool result message with a string content.</param>
    /// <param name="filePath">The path of the attached image file, if the marker was found.</param>
    /// <param name="mediaType">The media type of the attached image, if the marker was found.</param>
    /// <returns><see langword="true"/> if the tool result carries the image attachment marker; otherwise <see langword="false"/>.</returns>
    public static bool TryParseToolMessage(JsonObject toolMessage, out string filePath, out string mediaType)
    {
      filePath = string.Empty;
      mediaType = string.Empty;
      if (toolMessage["content"] is not JsonValue contentValue || contentValue.GetValueKind() != JsonValueKind.String)
        return false;

      // The tool result content is the serialized Mcp CallToolResult:
      // { "content": [ { "type": "text", "text": "<tool json>" } ] }
      // The content can be truncated (see ChatConversationPruner.CapToolResult) or otherwise not be valid
      // JSON, so all parsing is guarded; a result that cannot be parsed is simply not an image attachment.
      try
      {
        if (JsonNode.Parse(contentValue.GetValue<string>()) is not JsonObject resultObject
          || resultObject["content"] is not JsonArray contentArray)
          return false;

        foreach (var item in contentArray.OfType<JsonObject>())
        {
          if (item["type"] is not JsonValue typeValue || typeValue.GetValueKind() != JsonValueKind.String || typeValue.GetValue<string>() != "text")
            continue;
          if (item["text"] is not JsonValue textValue || textValue.GetValueKind() != JsonValueKind.String)
            continue;

          if (JsonNode.Parse(textValue.GetValue<string>()) is JsonObject toolObject
            && toolObject["ImageAttachment"] is JsonObject attachment
            && attachment["Path"] is JsonValue pathValue && pathValue.GetValueKind() == JsonValueKind.String
            && attachment["MediaType"] is JsonValue mediaValue && mediaValue.GetValueKind() == JsonValueKind.String)
          {
            filePath = pathValue.GetValue<string>();
            mediaType = mediaValue.GetValue<string>();
            return true;
          }
        }
      }
      catch (JsonException)
      {
        return false;
      }

      return false;
    }

    private static string ReadImageAsBase64(string filePath)
      => Convert.ToBase64String(File.ReadAllBytes(filePath));
  }
}
