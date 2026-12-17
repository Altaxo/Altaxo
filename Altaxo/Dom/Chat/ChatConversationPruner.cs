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
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Altaxo.Chat
{
  /// <summary>
  /// Builds the message array of an LLM request from the conversation history, evicting the content of old tool results.
  /// </summary>
  /// <remarks>
  /// Tool results (e.g., chunked file reads) accumulate quickly and would otherwise be re-sent with every request,
  /// exhausting the context window of the language model. This helper keeps the most recent tool results in full and
  /// replaces the content of older, larger tool results with a short placeholder. The message structure itself
  /// (roles and tool-call identifiers) is preserved, so the request remains protocol-valid. Small tool results
  /// (e.g., error messages) are never evicted.
  /// </remarks>
  internal static class ChatConversationPruner
  {
    /// <summary>
    /// The number of most recent tool results that are sent to the model in full.
    /// </summary>
    private const int NumberOfRecentToolResultsKeptInFull = 2;

    /// <summary>
    /// Tool results shorter than this number of characters are never evicted, because they typically carry
    /// error information that the model still needs.
    /// </summary>
    private const int MinimumLengthForEviction = 256;

    /// <summary>
    /// The maximum length of a single tool result, in characters. Tool results longer than this are truncated
    /// when they are added to the conversation, so that a single tool call cannot exhaust the context window
    /// of the language model. The value is chosen so that the chunked ReadFile tool (whose chunks are at most
    /// 32768 characters plus JSON escaping overhead) is never truncated.
    /// </summary>
    private const int MaximumToolResultLength = 131072;

    /// <summary>
    /// Builds the message array for an LLM request from the conversation history.
    /// </summary>
    /// <param name="conversation">The full conversation history, oldest message first.</param>
    /// <returns>A new message array in which the content of old tool results is replaced by placeholders.</returns>
    public static JsonArray BuildRequestMessages(IReadOnlyList<JsonObject> conversation)
    {
      var messages = new JsonArray();
      var toolResultsSeen = 0;
      for (var i = conversation.Count - 1; i >= 0; --i)
      {
        var item = conversation[i];
        if (IsToolMessage(item) && ++toolResultsSeen > NumberOfRecentToolResultsKeptInFull && GetContentLength(item) >= MinimumLengthForEviction)
        {
          var clone = (JsonObject)item.DeepClone();
          var name = item["name"] is JsonValue nameValue && nameValue.GetValueKind() == JsonValueKind.String ? nameValue.GetValue<string>() : null;
          clone["content"] = string.IsNullOrEmpty(name)
            ? "[The content of this tool result was removed from the context to save space.]"
            : $"[The content of the tool result of '{name}' was removed from the context to save space.]";
          messages.Insert(0, clone);
        }
        else
        {
          messages.Insert(0, item.DeepClone());
        }
      }
      return messages;
    }

    /// <summary>
    /// Caps the length of a tool result so that a single tool call cannot exhaust the context window.
    /// </summary>
    /// <param name="content">The serialized tool result.</param>
    /// <returns>The content unchanged if it is within the limit; otherwise a truncated version with an explanatory note.</returns>
    public static string CapToolResult(string content)
    {
      if (content.Length <= MaximumToolResultLength)
        return content;

      var end = MaximumToolResultLength;
      // Do not split a surrogate pair at the truncation boundary, which would leave a lone surrogate.
      if (end < content.Length && char.IsHighSurrogate(content[end - 1]) && char.IsLowSurrogate(content[end]))
        --end;

      return content.Substring(0, end)
        + $"\n\n[Note: The tool result was truncated at {end} characters to protect the context window. Request the remaining content with a more targeted call, for example by reading a file in smaller chunks.]";
    }

    private static bool IsToolMessage(JsonObject message)
      => message["role"] is JsonValue role
        && role.GetValueKind() == JsonValueKind.String
        && role.GetValue<string>() == "tool";

    private static int GetContentLength(JsonObject message)
      => message["content"] is { } content && content.GetValueKind() == JsonValueKind.String
        ? content.GetValue<string>().Length
        : 0;
  }
}
