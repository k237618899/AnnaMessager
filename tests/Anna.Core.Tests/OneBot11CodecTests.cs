using System.Collections.Generic;
using System.Threading.Tasks;
using Anna.Core.Backends.OneBot11;
using Anna.Core.Domain;
using Anna.Core.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class OneBot11CodecTests
    {
        [Fact]
        public void Parse_Mface_Returns_ImageSegment_With_IsSticker_True()
        {
            var payload = new JArray
            {
                new JObject
                {
                    ["type"] = "mface",
                    ["data"] = new JObject
                    {
                        ["url"] = "https://gxh.vip.qq.com/club/item/parcel/item/aa/bb.png",
                        ["summary"] = "[開心]"
                    }
                }
            };

            var segments = OneBot11SegmentCodec.Parse(payload);
            var img = Assert.IsType<ImageSegment>(Assert.Single(segments));
            Assert.True(img.IsSticker);
            Assert.Equal("https://gxh.vip.qq.com/club/item/parcel/item/aa/bb.png", img.Url);
            Assert.Equal("[開心]", img.Summary);
        }

        [Fact]
        public void Parse_Image_With_Dimensions_Extracts_Width_And_Height()
        {
            var payload = new JArray
            {
                new JObject
                {
                    ["type"] = "image",
                    ["data"] = new JObject
                    {
                        ["url"] = "https://img.test/pepe.png",
                        ["sub_type"] = "1",
                        ["width"] = 128,
                        ["height"] = 128
                    }
                }
            };

            var segments = OneBot11SegmentCodec.Parse(payload);
            var img = Assert.IsType<ImageSegment>(Assert.Single(segments));
            Assert.True(img.IsSticker);
            Assert.Equal(128, img.Width);
            Assert.Equal(128, img.Height);
        }

        [Fact]
        public void Serialize_Outgoing_Sticker_Emits_SubType_One()
        {
            var serialized = OneBot11SegmentCodec.SerializeOutgoing(new List<UnifiedSegment>
            {
                new ImageSegment { Url = "https://p.qpic.cn/qq_expression/abc/0", IsSticker = true }
            });

            var item = Assert.IsType<JObject>(Assert.Single(serialized));
            Assert.Equal("image", item["type"]?.ToString());
            Assert.Equal("1", item["data"]?["sub_type"]?.ToString());
            Assert.Equal("https://p.qpic.cn/qq_expression/abc/0", item["data"]?["file"]?.ToString());
        }

        [Fact]
        public async Task GetCustomStickersAsync_ReturnsUrlsAndDegradesOn1404()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            var return1404 = false;
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                if (action == "fetch_custom_face")
                {
                    if (return1404)
                    {
                        return new JObject { ["status"] = "failed", ["retcode"] = 1404, ["echo"] = echo }.ToString();
                    }
                    return new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JArray { "https://p.qpic.cn/qq_expression/1/0", "https://p.qpic.cn/qq_expression/2/0" }
                    }.ToString();
                }
                return null;
            };

            using var backend = new OneBot11Backend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            var stickers = await backend.GetCustomStickersAsync(16);
            Assert.Equal(2, stickers.Count);
            Assert.True(backend.Capabilities.SupportsCustomStickers);

            return1404 = true;
            var empty = await backend.GetCustomStickersAsync(16);
            Assert.Empty(empty);
            Assert.False(backend.Capabilities.SupportsCustomStickers);
        }

        [Fact]
        public async Task GetCustomStickersAsync_CapsReturnedListToRequestedCount()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var arr = new JArray();
                for (int i = 0; i < 60; i++) arr.Add($"https://p.qpic.cn/qq_expression/{i}/0");
                return new JObject { ["status"] = "ok", ["retcode"] = 0, ["echo"] = echo, ["data"] = arr }.ToString();
            };

            using var backend = new OneBot11Backend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            var limited = await backend.GetCustomStickersAsync(16);
            Assert.Equal(16, limited.Count);
        }

        [Fact]
        public async Task GroupMessage_ExtractsSenderTitleAndRoleFallback()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            using var backend = new OneBot11Backend(wsFactory);
            await backend.ConnectAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });

            UnifiedMessage? lastMsg = null;
            backend.MessageReceived += (_, m) => lastMsg = m;

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 999,
                ["user_id"] = 123,
                ["message_id"] = 1,
                ["sender"] = new JObject { ["nickname"] = "Dora", ["role"] = "admin", ["title"] = "大佬" },
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "hi" } } }
            }.ToString());

            Assert.Equal("大佬", lastMsg?.SenderTitle);

            wsFactory.Latest.SimulateIncomingText(new JObject
            {
                ["post_type"] = "message",
                ["message_type"] = "group",
                ["group_id"] = 999,
                ["user_id"] = 124,
                ["message_id"] = 2,
                ["sender"] = new JObject { ["nickname"] = "Boss", ["role"] = "owner", ["title"] = "" },
                ["message"] = new JArray { new JObject { ["type"] = "text", ["data"] = new JObject { ["text"] = "boss" } } }
            }.ToString());

            Assert.Equal("群主", lastMsg?.SenderTitle);
        }
    }
}
