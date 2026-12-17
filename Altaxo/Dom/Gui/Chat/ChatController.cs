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
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Altaxo.Chat;
using Altaxo.Gui.Workbench;
using Altaxo.Main.Services;

namespace Altaxo.Gui.Chat
{
  /// <summary>
  /// Defines the view used by the Mcp chat pad.
  /// </summary>
  public interface IChatView : IDataContextAwareView
  {
  }

  /// <summary>
  /// Displays one message in the Mcp chat conversation.
  /// </summary>
  public sealed class McpChatMessageViewModel : INotifyPropertyChanged
  {
    private readonly StringBuilder _text = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="McpChatMessageViewModel"/> class.
    /// </summary>
    /// <param name="role">The message role.</param>
    /// <param name="text">The message text.</param>
    /// <param name="attachmentName">The optional name of an image or document attached to the message.</param>
    public McpChatMessageViewModel(string role, string text, string? attachmentName = null)
    {
      Role = role;
      _text.Append(text);
      AttachmentName = attachmentName;
    }

    /// <summary>
    /// Gets the message role.
    /// </summary>
    public string Role { get; }

    /// <summary>
    /// Gets the message text.
    /// </summary>
    public string Text => _text.ToString();

    /// <summary>
    /// Occurs when a message property changes.
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Appends a streamed text chunk.
    /// </summary>
    /// <param name="text">The text chunk.</param>
    internal void AppendText(string text)
    {
      _text.Append(text);
      PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
    }

    /// <summary>
    /// Gets the name of the image or document attached to the message, if any.
    /// </summary>
    public string? AttachmentName { get; }
  }

  /// <summary>
  /// Provides the view model and conversation behavior for the Mcp chat pad.
  /// </summary>
  [ExpectedTypeOfView(typeof(IChatView))]
  public sealed class ChatController : AbstractPadContent
  {
    private IChatView? _view;
    private IChatSession? _session;
    private IChatService? _chatServiceConfiguration;
    private CancellationTokenSource? _activeRequest;
    private string _inputText = string.Empty;
    private string _statusText = "Ready";
    private bool _isBusy;
    private bool _disposed;
    private byte[]? _pendingImageData;
    private string? _pendingImageMediaType;
    private string? _pendingImageName;
    private string? _pendingFileText;
    private string? _pendingFileName;
    private string? _pendingFilePath;
    private const int MaximumImageSizeInBytes = 20 * 1024 * 1024;
    private const long MaximumDocumentSizeInBytes = 50 * 1024 * 1024;
    private const int MaximumInlineFileCharacters = 100_000;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChatController"/> class.
    /// </summary>
    public ChatController()
    {
    }

    /// <summary>
    /// Gets the messages displayed in the conversation.
    /// </summary>
    public ObservableCollection<McpChatMessageViewModel> Messages { get; } = new ObservableCollection<McpChatMessageViewModel>();

    /// <summary>
    /// Gets or sets the text currently entered by the user.
    /// </summary>
    public string InputText
    {
      get => _inputText;
      set
      {
        if (_inputText != value)
        {
          _inputText = value;
          OnPropertyChanged(nameof(InputText));
          CmdSend.OnCanExecuteChanged();
        }
      }
    }

    /// <summary>
    /// Gets a value indicating whether a request is in progress.
    /// </summary>
    public bool IsBusy
    {
      get => _isBusy;
      private set
      {
        if (_isBusy != value)
        {
          _isBusy = value;
          OnPropertyChanged(nameof(IsBusy));
          CmdSend.OnCanExecuteChanged();
          CmdCancel.OnCanExecuteChanged();
          CmdAttachFile.OnCanExecuteChanged();
          CmdRemoveAttachment.OnCanExecuteChanged();
        }
      }
    }

    /// <summary>
    /// Gets the current activity or error message.
    /// </summary>
    public string StatusText
    {
      get => _statusText;
      private set
      {
        if (_statusText != value)
        {
          _statusText = value;
          OnPropertyChanged(nameof(StatusText));
        }
      }
    }

    /// <summary>
    /// Gets the command used to submit a prompt.
    /// </summary>
    public RelayCommand CmdSend => field ??= new RelayCommand(() => _ = SendAsync(), () => !IsBusy && (!string.IsNullOrWhiteSpace(InputText) || _pendingImageData is not null || _pendingFileText is not null));

    /// <summary>
    /// Gets the command used to cancel an active request.
    /// </summary>
    public RelayCommand CmdCancel => field ??= new RelayCommand(() => _activeRequest?.Cancel(), () => IsBusy);

    /// <summary>
    /// Gets the command used to show the chat service settings dialog.
    /// </summary>
    public RelayCommand CmdShowSettings => field ??= new RelayCommand(ShowChatServiceSettingsDialog, () => !IsBusy);



    /// <summary>
    /// Gets the command used to attach an image or document from a file.
    /// </summary>
    public RelayCommand CmdAttachFile => field ??= new RelayCommand(AttachFile, () => !IsBusy);

    /// <summary>
    /// Gets the command used to remove the pending attachment.
    /// </summary>
    public RelayCommand CmdRemoveAttachment => field ??= new RelayCommand(ClearPendingAttachment, () => !IsBusy && (_pendingImageData is not null || _pendingFileText is not null));


    /// <summary>
    /// Gets the name of the image or document currently attached to the unsent message, if any.
    /// </summary>
    public string? PendingAttachmentName => _pendingImageName ?? _pendingFileName;

    /// <summary>
    /// Attaches an image copied to the clipboard. Clipboard images are encoded as PNG.
    /// </summary>
    /// <param name="imageData">The encoded PNG image data.</param>
    /// <exception cref="ArgumentNullException"><paramref name="imageData"/> is <see langword="null"/>.</exception>
    public void AttachClipboardImage(byte[] imageData)
    {
      ArgumentNullException.ThrowIfNull(imageData);
      SetPendingImage(imageData, "image/png", "Clipboard image.png");
    }

    /// <inheritdoc/>
    public override object? ViewObject
    {
      get => _view;
      set
      {
        if (!ReferenceEquals(_view, value))
        {
          if (_view is not null)
            _view.DataContext = null;

          _view = value as IChatView;
          if (_view is not null)
            _view.DataContext = this;
        }
      }
    }

    /// <inheritdoc/>
    public override object ModelObject => null!;

    /// <inheritdoc/>
    public override void Dispose()
    {
      _disposed = true;
      _activeRequest?.Cancel();
      base.Dispose();

      if (_session is not null)
      {
        var disposeTask = _session.DisposeAsync().AsTask();
        Altaxo.Current.GetService<IShutdownService>()?.AddBackgroundTask(disposeTask);
        _session = null;
      }
    }

    private async Task SendAsync()
    {
      var prompt = InputText.Trim();
      if ((prompt.Length == 0 && _pendingImageData is null && _pendingFileText is null) || IsBusy || _disposed)
        return;

      var imageData = _pendingImageData;
      var imageMediaType = _pendingImageMediaType;
      var imageName = _pendingImageName;
      var fileText = _pendingFileText;
      var fileName = _pendingFileName;
      var filePath = _pendingFilePath;
      InputText = string.Empty;
      ClearPendingAttachment();

      // The displayed message shows only what the user typed; the attached file content is
      // prepended to the prompt sent to the model.
      var apiPrompt = prompt;
      if (fileText is not null)
      {
        var fileBlock = fileText.Length <= MaximumInlineFileCharacters
          ? $"[Attached file '{fileName}':]\n{fileText}"
          : $"[Attached file '{fileName}' is too large to inline ({fileText.Length} characters of extracted text). The file is located at '{filePath}'; use the ReadFile tool to read it in chunks.]";
        apiPrompt = prompt.Length > 0 ? $"{fileBlock}\n\n{prompt}" : fileBlock;
      }

      Messages.Add(new McpChatMessageViewModel("You", prompt, imageName ?? fileName));
      IsBusy = true;
      StatusText = "Waiting for the assistant...";

      var cancellationTokenSource = new CancellationTokenSource();
      _activeRequest = cancellationTokenSource;
      try
      {
        var chatServiceConfiguration = ChatServiceRouter.GetConfiguredChatService();
        if (chatServiceConfiguration is null)
        {
          ShowChatServiceSettingsDialog();
          chatServiceConfiguration = ChatServiceRouter.GetConfiguredChatService();
          if (chatServiceConfiguration is null)
          {

            StatusText = "Chat service is not configured";
            return;
          }
        }

        if (_session is null || !_chatServiceConfiguration!.Equals(chatServiceConfiguration))
        {
          if (_session is not null)
            await _session.DisposeAsync();
          _session = null;
          _chatServiceConfiguration = chatServiceConfiguration;
          _session = ChatServiceRouter.CreateSession(chatServiceConfiguration);
        }

        if (_session is null)
          return;

        var assistantMessage = new McpChatMessageViewModel(_chatServiceConfiguration.Model, string.Empty);
        if (!_disposed)
        {
          Messages.Add(assistantMessage);
        }

        bool hasError = false;
        await foreach (var text in _session.StreamAsync(apiPrompt, cancellationTokenSource.Token, imageData, imageMediaType))
        {
          if (!_disposed)
          {
            assistantMessage.AppendText(text);
            hasError = text.ToLowerInvariant().Contains("error") || text.ToLowerInvariant().Contains("exception");
          }
        }
        StatusText = "Ready";
        if (!hasError)
        {
          RecentlyUsedChatServices.AddToRecentlyUsedChatServices(chatServiceConfiguration);
        }
      }
      catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
      {
        if (!_disposed)
          Messages.Add(new McpChatMessageViewModel("System", "Request cancelled."));
        StatusText = "Cancelled";
      }
      catch (Exception ex)
      {
        if (!_disposed)
          Messages.Add(new McpChatMessageViewModel("Error", ex.Message));
        StatusText = "Request failed";
      }
      finally
      {
        _activeRequest = null;
        cancellationTokenSource.Dispose();
        IsBusy = false;
      }
    }

    private void ShowChatServiceSettingsDialog()
    {
      var chatService = ChatServiceRouter.GetConfiguredChatService();
      var controller = (IMVCANController)Current.Gui.GetController(new object[] { chatService }, typeof(IChatService), typeof(IMVCANController), UseDocument.Directly);

      if (Current.Gui.ShowDialog(controller, "Chat service settings", showApplyButton: false))
      {
        chatService = (IChatService)controller.ModelObject;
        Current.PropertyService.SetValue(ChatServiceRouter.PropertyKeyChatService, chatService);
      }
    }

    private void AttachFile()
    {
      var options = new OpenFileOptions { Title = "Attach file to chat" };
      options.AddFilter("*.png;*.jpg;*.jpeg;*.gif;*.webp", "Image files (*.png;*.jpg;*.jpeg;*.gif;*.webp)");
      var documentExtensions = string.Join(";", AltaxoFileSystemToolProvider.SupportedFileTypes.Keys.Select(extension => "*" + extension));
      options.AddFilter(documentExtensions, "Document files (" + documentExtensions + ")");
      if (!Current.Gui.ShowOpenFileDialog(options))
        return;

      AttachFileFromPath(options.FileName);
    }

    /// <summary>
    /// Attaches the file at the given path to the unsent message. Images are attached as image
    /// content; documents are attached as extracted text. This is used by the attach command and
    /// by pasting files from the clipboard.
    /// </summary>
    /// <param name="filePath">The path of the file to attach.</param>
    /// <exception cref="ArgumentException"><paramref name="filePath"/> is null or whitespace.</exception>
    public void AttachFileFromPath(string filePath)
    {
      ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

      var mediaType = GetImageMediaType(filePath);
      if (mediaType is not null)
      {
        AttachImage(filePath, mediaType);
        return;
      }

      var extension = Path.GetExtension(filePath);
      if (!AltaxoFileSystemToolProvider.SupportedFileTypes.TryGetValue(extension, out var documentMediaType))
      {
        Current.Gui.ErrorMessageBox("The selected file type is not supported.");
        return;
      }

      try
      {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length > MaximumDocumentSizeInBytes)
        {
          Current.Gui.ErrorMessageBox($"The file must not exceed {MaximumDocumentSizeInBytes / (1024 * 1024)} MB.");
          return;
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
      {
        Current.Gui.ErrorMessageBox(ex.Message);
        return;
      }

      _ = AttachDocumentAsync(filePath, documentMediaType);
    }

    private void AttachImage(string filePath, string mediaType)
    {
      try
      {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length > MaximumImageSizeInBytes)
        {
          Current.Gui.ErrorMessageBox("The image must not exceed 20 MB.");
          return;
        }

        SetPendingImage(File.ReadAllBytes(filePath), mediaType, Path.GetFileName(filePath));
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
      {
        Current.Gui.ErrorMessageBox(ex.Message);
      }
    }

    private async Task AttachDocumentAsync(string filePath, string? mediaType)
    {
      IsBusy = true;
      StatusText = "Extracting file content...";
      try
      {
        string text;
        if (mediaType is null)
        {
          text = await File.ReadAllTextAsync(filePath);
        }
        else
        {
          using var stream = File.OpenRead(filePath);
          var document = await new OfficePdfReader().ReadAsync(stream, filePath, mediaType);
          text = string.Join("\n\n", document.Sections.Select(section => section.GetMarkdown()));
        }

        if (string.IsNullOrWhiteSpace(text))
        {
          Current.Gui.ErrorMessageBox("The selected file contains no extractable text.");
          return;
        }

        _pendingFileText = text;
        _pendingFileName = Path.GetFileName(filePath);
        _pendingFilePath = filePath;
        OnPropertyChanged(nameof(PendingAttachmentName));
        CmdSend.OnCanExecuteChanged();
        CmdRemoveAttachment.OnCanExecuteChanged();
      }
      catch (Exception ex)
      {
        Current.Gui.ErrorMessageBox(ex.Message);
      }
      finally
      {
        IsBusy = false;
        StatusText = "Ready";
      }
    }

    private void SetPendingImage(byte[] imageData, string mediaType, string imageName)
    {
      if (imageData.Length == 0)
      {
        Current.Gui.ErrorMessageBox("The selected image is empty.");
        return;
      }
      if (imageData.Length > MaximumImageSizeInBytes)
      {
        Current.Gui.ErrorMessageBox("The image must not exceed 20 MB.");
        return;
      }

      _pendingImageData = imageData;
      _pendingImageMediaType = mediaType;
      _pendingImageName = imageName;
      OnPropertyChanged(nameof(PendingAttachmentName));
      CmdSend.OnCanExecuteChanged();
      CmdRemoveAttachment.OnCanExecuteChanged();
    }

    private void ClearPendingAttachment()
    {
      _pendingImageData = null;
      _pendingImageMediaType = null;
      _pendingImageName = null;
      _pendingFileText = null;
      _pendingFileName = null;
      _pendingFilePath = null;
      OnPropertyChanged(nameof(PendingAttachmentName));
      CmdSend.OnCanExecuteChanged();
      CmdRemoveAttachment.OnCanExecuteChanged();
    }

    private static string? GetImageMediaType(string fileName)
    {
      return Path.GetExtension(fileName).ToLowerInvariant() switch
      {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => null
      };
    }

  }
}
