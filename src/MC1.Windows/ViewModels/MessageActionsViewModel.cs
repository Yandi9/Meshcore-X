using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Utilities;
using MC1.Windows.Services;

namespace MC1.Windows.ViewModels;

/// <summary>What can be done with a message: reactions, quick replies, and the rest.</summary>
public sealed partial class MessageActionsViewModel : ViewModelBase
{
    private readonly ConversationViewModel _chat;

    public MessageActionsViewModel(MessageItemViewModel message, bool emojiOnly = false)
    {
        Message = message;
        _chat = message.Conversation;
        EmojiOnly = emojiOnly;
        CanReact = message.RoomRecord is null || _chat.CanPost;
        ShowReactions = CanReact && _chat.CanPost;
        if (emojiOnly || message.IsOutgoing || !_chat.CanPost) return;
        var settings = Core.Settings.Current.QuickReplies;
        var context = QuickReplyContexts.For(message);
        QuickReplies = settings.Items.Where(i => !i.IsMessage)
            .Select(i => QuickReplyText.Resolve(i.Text, context, settings, out _)).OfType<string>().Distinct().ToList();
    }

    public MessageItemViewModel Message { get; }
    public bool EmojiOnly { get; }
    public bool ShowActions => !EmojiOnly;
    public bool CanReact { get; }
    public bool ShowReactions { get; }
    public IReadOnlyList<string> Emoji => _chat.QuickEmoji;
    public IReadOnlyList<string> QuickReplies { get; } = [];
    public bool HasQuickReplies => QuickReplies.Count > 0;
    [ObservableProperty] private bool _showAllEmoji;

    public bool CanReply => _chat.CanPost;
    public bool CanCopy => !Message.HasPicture;
    public bool CanMention => Message.CanShowSender && _chat.CanPost;
    public bool CanResend => Message.CanResend;
    public bool CanBlock => Message.IsChannelIncoming;
    public bool CanDelete => Message.Record is not null;

    /// <summary>Set by the menu: closes it.</summary>
    public Action? Close { get; set; }

    private void Do(Action action)
    {
        Close?.Invoke();
        action();
    }

    [RelayCommand] private void React(string emoji) => Do(() => Message.ReactCommand.Execute(emoji));
    [RelayCommand] private void MoreEmoji() => ShowAllEmoji = !ShowAllEmoji;
    [RelayCommand] private void UseQuickReply(string text) => Do(() => _chat.InsertQuick(text));
    [RelayCommand] private void Customize() => Do(() => _chat.ManageQuickRepliesCommand.Execute(null));
    [RelayCommand] private void Reply() => Do(() => _chat.ReplyCommand.Execute(Message));
    [RelayCommand] private void Copy() => Do(() => _chat.CopyCommand.Execute(Message));
    [RelayCommand] private void Mention() => Do(() => _chat.MentionSenderCommand.Execute(Message));
    [RelayCommand] private void Resend() => Do(() => _chat.ResendCommand.Execute(Message));
    [RelayCommand] private void Details() => Do(() => _chat.ShowDetailsCommand.Execute(Message));
    [RelayCommand] private void Block() => Do(() => _chat.BlockSenderCommand.Execute(Message));
    [RelayCommand] private void Delete() => Do(() => _chat.DeleteCommand.Execute(Message));
}

public sealed record QuickMessageItem(string Text, string? Problem)
{
    public bool IsUsable => Problem is null;
}
