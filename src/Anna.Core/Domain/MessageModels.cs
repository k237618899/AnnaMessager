using System;
using System.Collections.Generic;
using System.Linq;
using Anna.Core.Mvvm;
using Newtonsoft.Json;

namespace Anna.Core.Domain
{
    public enum MessageSendState
    {
        Sent = 0,
        Sending = 1,
        Failed = 2,
        Recalled = 3
    }

    /// <summary>
    /// Unified message entity shared across UI, storage, and all protocol backends.
    /// </summary>
    public sealed class UnifiedMessage : ObservableObject
    {
        public string MessageId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public ConversationKey Conversation { get; set; }
        public string SenderId { get; set; } = string.Empty;
        public string SenderName { get; set; } = string.Empty;
        public string SenderTitle { get; set; } = string.Empty;
        public string SenderAvatarUrl { get; set; } = string.Empty;
        public bool IsFromSelf { get; set; }
        public DateTimeOffset Timestamp { get; set; }
        public MessageSendState SendState { get; set; } = MessageSendState.Sent;
        public IList<UnifiedSegment> Segments { get; set; } = new List<UnifiedSegment>();
        public string FallbackText { get; set; } = string.Empty;

        private bool _isAudioPlaying;
        private int _audioRemainingSeconds = -1;
        private string _audioStatusOverride;

        [JsonIgnore]
        public string SenderInitial => ConversationSummary.ExtractInitial(!string.IsNullOrWhiteSpace(SenderName) ? SenderName : SenderId);

        [JsonIgnore]
        public string AudioPlayGlyph => _isAudioPlaying ? "\uE769" : "\uE768";

        [JsonIgnore]
        public string AudioDurationText
        {
            get
            {
                if (!string.IsNullOrEmpty(_audioStatusOverride))
                {
                    return _audioStatusOverride;
                }
                if (_audioRemainingSeconds >= 0 && (_isAudioPlaying || _audioRemainingSeconds > 0))
                {
                    return FormatSeconds(_audioRemainingSeconds);
                }
                var audio = Segments?.OfType<AudioSegment>().FirstOrDefault();
                if (audio != null && audio.DurationSeconds > 0)
                {
                    return FormatSeconds(audio.DurationSeconds);
                }
                return "語音";
            }
        }

        public void UpdateAudioPlaybackState(bool isPlaying, int? remainingSeconds = null, string statusOverride = null)
        {
            _isAudioPlaying = isPlaying;
            if (remainingSeconds.HasValue)
            {
                _audioRemainingSeconds = remainingSeconds.Value;
            }
            else if (!isPlaying && string.IsNullOrEmpty(statusOverride))
            {
                _audioRemainingSeconds = -1;
            }
            _audioStatusOverride = statusOverride;
            OnPropertyChanged(nameof(AudioPlayGlyph));
            OnPropertyChanged(nameof(AudioDurationText));
        }

        private static string FormatSeconds(int totalSeconds)
        {
            if (totalSeconds < 0) totalSeconds = 0;
            var mins = totalSeconds / 60;
            var secs = totalSeconds % 60;
            return $"{mins}:{secs:00}";
        }

        public string GetPreviewText()
        {
            var preview = SegmentPreviewFormatter.BuildPreviewText(Segments);
            return !string.IsNullOrEmpty(preview) ? preview : FallbackText;
        }

        public void NotifyUiRefreshed()
        {
            OnPropertyChanged(string.Empty);
        }
    }

    public sealed class HistoryPage
    {
        public IList<UnifiedMessage> Messages { get; set; } = new List<UnifiedMessage>();
        public string NextCursor { get; set; }
        public bool HasMore { get; set; }
        public bool Complete { get; set; } = true;
        public bool Retryable { get; set; }
        public string Error { get; set; }
    }

    public sealed class SendMessageResult
    {
        public bool Success { get; set; }
        public string MessageId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public DateTimeOffset Timestamp { get; set; }
        public string ErrorMessage { get; set; }
        public IList<UnifiedSegment> Segments { get; set; }
    }

    public sealed class MessageRecalledNotice
    {
        public ConversationKey Conversation { get; set; }
        public string MessageId { get; set; } = string.Empty;
        public string OperatorId { get; set; } = string.Empty;
    }

    public sealed class MessageRemovedNotice
    {
        public ConversationKey Conversation { get; set; }
        public string MessageId { get; set; } = string.Empty;
    }

    public sealed class ConnectionChangedNotice
    {
        public ConnectionState State { get; set; }
        public string Reason { get; set; }
    }
}
