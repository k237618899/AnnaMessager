using System.Linq;
using System.Threading.Tasks;
using Anna.Core.Backends.Common;
using Anna.Core.Domain;
using Anna.Core.State;
using Anna.Core.Tests.Fakes;
using Anna.Core.ViewModels;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Anna.Core.Tests
{
    public sealed class ContactsViewModelTests
    {
        private static async Task<ChatSessionStore> CreateStoreWithFriendsAsync()
        {
            var wsFactory = new FakeWebSocketTransportFactory();
            wsFactory.AutoResponder = payload =>
            {
                var req = JObject.Parse(payload);
                var echo = req["echo"]?.ToString();
                var action = req["action"]?.ToString();
                return action switch
                {
                    "get_login_info" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{\"user_id\":100,\"nickname\":\"Me\"}}}}",
                    "get_friends_with_category" => new JObject
                    {
                        ["status"] = "ok",
                        ["retcode"] = 0,
                        ["echo"] = echo,
                        ["data"] = new JArray
                        {
                            new JObject
                            {
                                ["categoryName"] = "Friends",
                                ["buddyList"] = new JArray
                                {
                                    new JObject { ["user_id"] = 1, ["nickname"] = "Alice" },
                                    new JObject { ["user_id"] = 2, ["nickname"] = "Bob" }
                                }
                            },
                            new JObject
                            {
                                ["categoryName"] = "Work",
                                ["buddyList"] = new JArray
                                {
                                    new JObject { ["user_id"] = 3, ["nickname"] = "Charlie" }
                                }
                            },
                            new JObject
                            {
                                ["categoryName"] = "",
                                ["buddyList"] = new JArray
                                {
                                    new JObject { ["user_id"] = 4, ["nickname"] = "NoCat" }
                                }
                            }
                        }
                    }.ToString(),
                    "get_group_list" => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":[]}}",
                    "get_recent_contact" => $"{{\"status\":\"failed\",\"retcode\":1404,\"echo\":\"{echo}\"}}",
                    _ => $"{{\"status\":\"ok\",\"retcode\":0,\"echo\":\"{echo}\",\"data\":{{}}}}"
                };
            };

            var store = new ChatSessionStore(new ChatBackendFactory(wsFactory, new FakeHttpTransport()));
            await store.ConnectAndSyncAsync(new ServerProfile
            {
                Protocol = BackendProtocol.OneBot11,
                ServerUrl = "ws://127.0.0.1:3001",
                HeartbeatTimeoutSeconds = 0
            });
            return store;
        }

        [Fact]
        public async Task Rebuild_Groups_Contacts_With_Default_First_Expanded()
        {
            using var store = await CreateStoreWithFriendsAsync();
            using var vm = new ContactsViewModel(store);

            // Headers: Friends (expanded), Work (collapsed), 未分組 (collapsed) -> 3 headers + 2 Friends = 5 entries
            Assert.Equal(5, vm.Entries.Count);
            Assert.True(vm.Entries[0].IsHeader);
            Assert.Equal("Friends", vm.Entries[0].CategoryName);
            Assert.True(vm.Entries[0].IsExpanded);
            Assert.Equal(2, vm.Entries[0].Count);

            var uncategorizedHeader = vm.Entries.Single(e => e.IsHeader && e.CategoryName == "未分組");
            Assert.Equal(1, uncategorizedHeader.Count);
            Assert.False(uncategorizedHeader.IsExpanded);
        }

        [Fact]
        public async Task ToggleCategory_Collapses_And_Expands_Entries()
        {
            using var store = await CreateStoreWithFriendsAsync();
            using var vm = new ContactsViewModel(store);

            vm.ToggleCategoryCommand.Execute("Friends");
            Assert.Equal(3, vm.Entries.Count); // All 3 headers collapsed

            vm.ToggleCategoryCommand.Execute("Work");
            Assert.Equal(4, vm.Entries.Count); // 3 headers + Charlie
            Assert.Contains(vm.Entries, e => !e.IsHeader && e.Contact?.UserId == "3");
        }

        [Fact]
        public async Task Search_With_Debounce_Expands_Matches_And_Restores_On_Clear()
        {
            using var store = await CreateStoreWithFriendsAsync();
            using var vm = new ContactsViewModel(store);

            vm.SearchQuery = "Charlie";
            await Task.Delay(350);

            Assert.Equal(2, vm.Entries.Count); // Work header + Charlie
            Assert.True(vm.Entries[0].IsExpanded);
            Assert.Equal("Charlie", vm.Entries[1].Contact?.Nickname);

            vm.SearchQuery = string.Empty;
            await Task.Delay(350);

            // Restored to initial state: Friends expanded, Work collapsed
            Assert.Equal(5, vm.Entries.Count);
            Assert.True(vm.Entries.Single(e => e.IsHeader && e.CategoryName == "Friends").IsExpanded);
            Assert.False(vm.Entries.Single(e => e.IsHeader && e.CategoryName == "Work").IsExpanded);
        }
    }
}
