using System;
using Anna.Core.Mvvm;
using Newtonsoft.Json;

namespace Anna.Core.Domain
{
    public enum ConversationType
    {
        Private = 0,
        Group = 1,
        Temp = 2
    }

    /// <summary>
    /// Protocol-agnostic identifier for a private chat, group chat, or temporary session.
    /// </summary>
    public readonly struct ConversationKey : IEquatable<ConversationKey>
    {
        public ConversationKey(ConversationType type, string peerId)
        {
            Type = type;
            PeerId = peerId ?? string.Empty;
        }

        public ConversationType Type { get; }
        public string PeerId { get; }

        public bool IsValid => !string.IsNullOrEmpty(PeerId);

        public bool Equals(ConversationKey other)
        {
            return Type == other.Type && string.Equals(PeerId, other.PeerId, StringComparison.Ordinal);
        }

        public override bool Equals(object obj)
        {
            return obj is ConversationKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((int)Type * 397) ^ StringComparer.Ordinal.GetHashCode(PeerId);
            }
        }

        public static bool operator ==(ConversationKey left, ConversationKey right) => left.Equals(right);
        public static bool operator !=(ConversationKey left, ConversationKey right) => !left.Equals(right);

        public override string ToString() => $"{Type}:{PeerId}";
    }

    public sealed class SelfProfile
    {
        public string UserId { get; set; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public string AvatarUrl { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
        public string Qid { get; set; } = string.Empty;
        public int Level { get; set; }
        public string Gender { get; set; } = string.Empty;
    }

    public sealed class ConversationSummary : ObservableObject
    {
        private string _title = string.Empty;
        private string _avatarUrl = string.Empty;
        private string _lastMessagePreview = string.Empty;
        private DateTimeOffset _lastMessageTime;
        private string _lastMessageId = string.Empty;
        private int _unreadCount;
        private bool _isPinned;
        private bool _isMuted;
        private string _platformCode = string.Empty;
        private bool _isAllPlatformFilterActive = true;

        internal bool SuppressNotifications { get; set; }

        public ConversationKey Key { get; set; }

        public string Title
        {
            get => _title;
            set
            {
                if (SetProperty(ref _title, value ?? string.Empty, nameof(Title)))
                {
                    if (!SuppressNotifications)
                    {
                        OnPropertyChanged(nameof(DisplayTitle));
                        OnPropertyChanged(nameof(DisplayInitial));
                    }
                }
            }
        }

        [JsonIgnore]
        public string DisplayTitle
        {
            get
            {
                if (string.IsNullOrEmpty(_title)) return string.Empty;
                return _title.StartsWith("[Teams] ", StringComparison.Ordinal)
                    ? _title.Substring(8).Trim()
                    : _title;
            }
        }

        [JsonIgnore]
        public string DisplayInitial => ExtractInitial(DisplayTitle);

        internal static string ExtractInitial(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "?";
            foreach (var ch in text.Trim())
            {
                if (char.IsLetterOrDigit(ch))
                {
                    return char.ToUpperInvariant(ch).ToString();
                }
            }
            return text.Trim()[0].ToString();
        }

        public string AvatarUrl
        {
            get => _avatarUrl;
            set => SetField(ref _avatarUrl, value ?? string.Empty, nameof(AvatarUrl));
        }

        public string LastMessagePreview
        {
            get => _lastMessagePreview;
            set => SetField(ref _lastMessagePreview, value ?? string.Empty, nameof(LastMessagePreview));
        }

        public DateTimeOffset LastMessageTime
        {
            get => _lastMessageTime;
            set => SetField(ref _lastMessageTime, value, nameof(LastMessageTime));
        }

        public string LastMessageId
        {
            get => _lastMessageId;
            set => SetField(ref _lastMessageId, value ?? string.Empty, nameof(LastMessageId));
        }

        public int UnreadCount
        {
            get => _unreadCount;
            set => SetField(ref _unreadCount, value, nameof(UnreadCount));
        }

        public bool IsPinned
        {
            get => _isPinned;
            set => SetField(ref _isPinned, value, nameof(IsPinned));
        }

        public bool IsMuted
        {
            get => _isMuted;
            set => SetField(ref _isMuted, value, nameof(IsMuted));
        }

        public string PlatformCode
        {
            get => _platformCode;
            set
            {
                var normalized = value ?? string.Empty;
                if (!string.Equals(_platformCode, normalized, StringComparison.Ordinal))
                {
                    SetField(ref _platformCode, normalized, nameof(PlatformCode));
                    if (!SuppressNotifications)
                    {
                        OnPropertyChanged(nameof(PlatformBadgeText));
                        OnPropertyChanged(nameof(PlatformBadgeColorHex));
                        OnPropertyChanged(nameof(ShowPlatformBadge));
                    }
                }
            }
        }

        [JsonIgnore]
        public bool IsAllPlatformFilterActive
        {
            get => _isAllPlatformFilterActive;
            set
            {
                if (_isAllPlatformFilterActive != value)
                {
                    SetField(ref _isAllPlatformFilterActive, value, nameof(IsAllPlatformFilterActive));
                    if (!SuppressNotifications)
                    {
                        OnPropertyChanged(nameof(ShowPlatformBadge));
                    }
                }
            }
        }

        [JsonIgnore]
        public bool ShowPlatformBadge => _isAllPlatformFilterActive && !string.IsNullOrEmpty(_platformCode);

        [JsonIgnore]
        public string PlatformBadgeText
        {
            get
            {
                switch ((_platformCode ?? string.Empty).ToLowerInvariant())
                {
                    case "qq": return "QQ";
                    case "teams": return "Tms";
                    case "whatsapp": return "WA";
                    case "line": return "Line";
                    case "telegram": return "TG";
                    default: return string.IsNullOrEmpty(_platformCode) ? string.Empty : _platformCode.ToUpperInvariant();
                }
            }
        }

        [JsonIgnore]
        public string PlatformBadgeColorHex
        {
            get
            {
                switch ((_platformCode ?? string.Empty).ToLowerInvariant())
                {
                    case "qq": return "#765CA8";
                    case "teams": return "#5B5FC7";
                    case "whatsapp": return "#25D366";
                    case "line": return "#06C755";
                    case "telegram": return "#26A5E4";
                    default: return "#6B7280";
                }
            }
        }

        public ConversationSummary Clone(bool suppressNotifications = false)
        {
            return new ConversationSummary
            {
                SuppressNotifications = suppressNotifications,
                Key = Key,
                _title = _title,
                _avatarUrl = _avatarUrl,
                _lastMessagePreview = _lastMessagePreview,
                _lastMessageTime = _lastMessageTime,
                _lastMessageId = _lastMessageId,
                _unreadCount = _unreadCount,
                _isPinned = _isPinned,
                _isMuted = _isMuted,
                _platformCode = _platformCode,
                _isAllPlatformFilterActive = _isAllPlatformFilterActive
            };
        }

        public void SyncFrom(ConversationSummary other)
        {
            if (other == null) return;
            Title = other.Title;
            AvatarUrl = other.AvatarUrl;
            LastMessagePreview = other.LastMessagePreview;
            LastMessageTime = other.LastMessageTime;
            LastMessageId = other.LastMessageId;
            UnreadCount = other.UnreadCount;
            IsPinned = other.IsPinned;
            IsMuted = other.IsMuted;
            PlatformCode = other.PlatformCode;
            IsAllPlatformFilterActive = other.IsAllPlatformFilterActive;
        }

        private void SetField<T>(ref T storage, T value, string propertyName)
        {
            if (SuppressNotifications)
            {
                storage = value;
                return;
            }
            SetProperty(ref storage, value, propertyName);
        }
    }

    public sealed class ContactInfo
    {
        public string UserId { get; set; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public string Remark { get; set; } = string.Empty;
        public string CategoryName { get; set; } = "Default";
        public int CategoryOrder { get; set; } = int.MaxValue;
        public string AvatarUrl { get; set; } = string.Empty;

        public string DisplayName => !string.IsNullOrEmpty(Remark) ? Remark : !string.IsNullOrEmpty(Nickname) ? Nickname : UserId;
    }

    public sealed class GroupInfo
    {
        public string GroupId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int MemberCount { get; set; }
        public int MaxMemberCount { get; set; }
        public string AvatarUrl { get; set; } = string.Empty;
    }

    public sealed class GroupMemberInfo
    {
        public string GroupId { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public string Card { get; set; } = string.Empty;
        public string Role { get; set; } = "member";
        public string AvatarUrl { get; set; } = string.Empty;

        public string DisplayName => !string.IsNullOrEmpty(Card) ? Card : !string.IsNullOrEmpty(Nickname) ? Nickname : UserId;
    }
}
