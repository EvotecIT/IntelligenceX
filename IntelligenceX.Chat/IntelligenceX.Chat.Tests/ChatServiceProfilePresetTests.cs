using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IntelligenceX.Chat.Abstractions.Protocol;
using IntelligenceX.Chat.Abstractions.Serialization;
using IntelligenceX.Chat.Profiles;
using IntelligenceX.Chat.Service;
using Xunit;

namespace IntelligenceX.Chat.Tests;

public sealed class ChatServiceProfilePresetTests {
    [Fact]
    public async Task HandleSetProfileAsync_BootstrapsMissingProfileFromDefaultsWithoutCopyingActiveProfile() {
        var dbPath = CreateTempProfileDbPath();
        try {
            var options = new ServiceOptions {
                StateDbPath = dbPath,
                Model = "previous-service-model"
            };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            var session = new ChatServiceSession(options, Stream.Null);

            await InvokeHandleSetProfileAsync(session, writer, new SetProfileRequest {
                RequestId = "req_bootstrap_profile",
                ProfileName = "fresh-native-profile",
                BootstrapMissingProfile = true,
                NewThread = false
            });
            writer.Flush();
            buffer.Position = 0;

            using var document = await JsonDocument.ParseAsync(buffer);
            var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
            Assert.True(Assert.IsType<AckMessage>(response).Ok);
            Assert.Equal("fresh-native-profile", options.ProfileName);
            Assert.Equal(new ServiceOptions().Model, options.Model);
            using var store = new SqliteServiceProfileStore(dbPath);
            Assert.Equal(new ServiceOptions().Model, (await store.GetAsync("fresh-native-profile", CancellationToken.None))?.Model);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleSetProfileAsync_BootstrapDoesNotOverwriteExistingProfile() {
        var dbPath = CreateTempProfileDbPath();
        try {
            SeedProfile(dbPath, "saved-profile", "saved-model", enableBuiltInPackLoading: true, enableDefaultPluginPaths: false);
            var options = new ServiceOptions { StateDbPath = dbPath };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            var session = new ChatServiceSession(options, Stream.Null);

            await InvokeHandleSetProfileAsync(session, writer, new SetProfileRequest {
                RequestId = "req_existing_profile",
                ProfileName = "saved-profile",
                BootstrapMissingProfile = true
            });
            writer.Flush();
            buffer.Position = 0;

            using var document = await JsonDocument.ParseAsync(buffer);
            var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
            Assert.True(Assert.IsType<AckMessage>(response).Ok);
            Assert.Equal("saved-model", options.Model);
            using var store = new SqliteServiceProfileStore(dbPath);
            Assert.Equal("saved-model", (await store.GetAsync("saved-profile", CancellationToken.None))?.Model);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleListProfilesAsync_IncludesBuiltInPluginOnlyPreset() {
        var dbPath = CreateTempProfileDbPath();
        try {
            var options = new ServiceOptions {
                StateDbPath = dbPath
            };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            var session = new ChatServiceSession(options, Stream.Null);
            var request = new ListProfilesRequest {
                RequestId = "req_profiles"
            };

            await InvokeHandleListProfilesAsync(session, writer, request);
            writer.Flush();
            buffer.Position = 0;

            using var document = await JsonDocument.ParseAsync(buffer);
            var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
            var profileList = Assert.IsType<ProfileListMessage>(response);

            Assert.Contains("plugin-only", profileList.Profiles);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleSetProfileAsync_AcceptsBuiltInPluginOnlyPresetWithoutStoredProfile() {
        var dbPath = CreateTempProfileDbPath();
        try {
            var options = new ServiceOptions {
                StateDbPath = dbPath
            };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            var session = new ChatServiceSession(options, Stream.Null);
            var request = new SetProfileRequest {
                RequestId = "req_profile_set",
                ProfileName = "plugin_only"
            };

            await InvokeHandleSetProfileAsync(session, writer, request);
            writer.Flush();
            buffer.Position = 0;

            using var document = await JsonDocument.ParseAsync(buffer);
            var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
            var ack = Assert.IsType<AckMessage>(response);

            Assert.True(ack.Ok);
            Assert.Equal("plugin-only", options.ProfileName);
            Assert.False(options.EnableBuiltInPackLoading);
            Assert.True(options.EnableDefaultPluginPaths);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleApplyRuntimeSettingsAsync_ClearsImageGenerationOutputCompression() {
        var options = new ServiceOptions {
            NoStateDb = true,
            ImageGenerationOutputCompression = 72
        };
        using var buffer = new MemoryStream();
        using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
        var session = new ChatServiceSession(options, Stream.Null);
        var request = new ApplyRuntimeSettingsRequest {
            RequestId = "req_runtime_clear_image_compression",
            ClearImageGenerationOutputCompression = true
        };

        await InvokeHandleApplyRuntimeSettingsAsync(session, writer, request);
        writer.Flush();
        buffer.Position = 0;

        using var document = await JsonDocument.ParseAsync(buffer);
        var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
        var ack = Assert.IsType<AckMessage>(response);

        Assert.True(ack.Ok);
        Assert.Null(options.ImageGenerationOutputCompression);
    }

    [Fact]
    public async Task HandleApplyRuntimeSettingsAsync_KeepsAServerKeyEncrypted_UntilItIsRemoved() {
        if (!OperatingSystem.IsWindows()) return;
        const string key = "made-up-key-for-this-test";
        var dbPath = CreateTempProfileDbPath();
        // What a desktop shell starts the service with: the profile is new the first time.
        string[] args = ["--state-db", dbPath, "--profile", "server-one", "--save-profile", "server-one", "--openai-transport", "compatible-http",
            "--openai-base-url", "https://models.example.com/v1", "--openai-auth-mode", "bearer"];
        ServiceOptions Start() {
            var options = ServiceOptions.Parse(args, out var error);
            Assert.True(string.IsNullOrWhiteSpace(error), error);
            return options;
        }
        async Task ApplyAsync(ServiceOptions options, string? value) {
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            await InvokeHandleApplyRuntimeSettingsAsync(new ChatServiceSession(options, Stream.Null), writer, new ApplyRuntimeSettingsRequest {
                RequestId = "req_key", OpenAIApiKey = value, ClearOpenAIApiKey = value is null, OpenAIAuthMode = "bearer", ProfileName = "server-one"
            });
            writer.Flush();
            var response = Encoding.UTF8.GetString(buffer.ToArray());
            Assert.True(Assert.IsType<AckMessage>(JsonSerializer.Deserialize(response, ChatServiceJsonContext.Default.ChatServiceMessage)).Ok, response);
            Assert.DoesNotContain(key, response);
        }
        try {
            Assert.Null(Start().OpenAIApiKey);
            await ApplyAsync(Start(), key);
            Assert.Equal(key, Start().OpenAIApiKey);
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(dbPath)!, Path.GetFileName(dbPath) + "*")) {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.Latin1);
                Assert.DoesNotContain(key, await reader.ReadToEndAsync());
            }
            await ApplyAsync(Start(), null);
            Assert.Null(Start().OpenAIApiKey);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleSetProfileAsync_LoadsSavedProfileNamedPluginOnly_BeforeBuiltInPreset() {
        var dbPath = CreateTempProfileDbPath();
        try {
            SeedProfile(dbPath, "plugin-only", "saved-plugin-model", enableBuiltInPackLoading: true, enableDefaultPluginPaths: false);

            var options = new ServiceOptions {
                StateDbPath = dbPath
            };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            var session = new ChatServiceSession(options, Stream.Null);
            var request = new SetProfileRequest {
                RequestId = "req_profile_set_saved_exact",
                ProfileName = "plugin-only"
            };

            await InvokeHandleSetProfileAsync(session, writer, request);
            writer.Flush();
            buffer.Position = 0;

            using var document = await JsonDocument.ParseAsync(buffer);
            var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
            var ack = Assert.IsType<AckMessage>(response);

            Assert.True(ack.Ok);
            Assert.Equal("plugin-only", options.ProfileName);
            Assert.Equal("saved-plugin-model", options.Model);
            Assert.True(options.EnableBuiltInPackLoading);
            Assert.False(options.EnableDefaultPluginPaths);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleSetProfileAsync_LoadsSavedProfileNamedPluginOnlyAlias_BeforeBuiltInPresetAlias() {
        var dbPath = CreateTempProfileDbPath();
        try {
            SeedProfile(dbPath, "plugin_only", "saved-plugin-alias-model", enableBuiltInPackLoading: true, enableDefaultPluginPaths: false);

            var options = new ServiceOptions {
                StateDbPath = dbPath
            };
            using var buffer = new MemoryStream();
            using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
            var session = new ChatServiceSession(options, Stream.Null);
            var request = new SetProfileRequest {
                RequestId = "req_profile_set_saved_alias",
                ProfileName = "plugin_only"
            };

            await InvokeHandleSetProfileAsync(session, writer, request);
            writer.Flush();
            buffer.Position = 0;

            using var document = await JsonDocument.ParseAsync(buffer);
            var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
            var ack = Assert.IsType<AckMessage>(response);

            Assert.True(ack.Ok);
            Assert.Equal("plugin_only", options.ProfileName);
            Assert.Equal("saved-plugin-alias-model", options.Model);
            Assert.True(options.EnableBuiltInPackLoading);
            Assert.False(options.EnableDefaultPluginPaths);
        } finally {
            TempPathTestHelper.TryDeleteFile(dbPath);
        }
    }

    [Fact]
    public async Task HandleListProfilesAsync_WithNoStateDb_ReturnsBuiltInPluginOnlyPreset() {
        var options = new ServiceOptions {
            NoStateDb = true
        };
        using var buffer = new MemoryStream();
        using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
        var session = new ChatServiceSession(options, Stream.Null);
        var request = new ListProfilesRequest {
            RequestId = "req_profiles_nostate"
        };

        await InvokeHandleListProfilesAsync(session, writer, request);
        writer.Flush();
        buffer.Position = 0;

        using var document = await JsonDocument.ParseAsync(buffer);
        var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
        var profileList = Assert.IsType<ProfileListMessage>(response);

        Assert.Equal(new[] { "plugin-only" }, profileList.Profiles);
    }

    [Fact]
    public async Task HandleSetProfileAsync_AcceptsBuiltInPluginOnlyPreset_WhenStateDbDisabled() {
        var options = new ServiceOptions {
            NoStateDb = true
        };
        using var buffer = new MemoryStream();
        using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
        var session = new ChatServiceSession(options, Stream.Null);
        var request = new SetProfileRequest {
            RequestId = "req_profile_set_nostate",
            ProfileName = "plugin-only"
        };

        await InvokeHandleSetProfileAsync(session, writer, request);
        writer.Flush();
        buffer.Position = 0;

        using var document = await JsonDocument.ParseAsync(buffer);
        var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
        var ack = Assert.IsType<AckMessage>(response);

        Assert.True(ack.Ok);
        Assert.Equal("plugin-only", options.ProfileName);
        Assert.False(options.EnableBuiltInPackLoading);
    }

    [Fact]
    public async Task HandleSetProfileAsync_NormalizesBuiltInPluginOnlyPresetAlias_WhenStateDbDisabled() {
        var options = new ServiceOptions {
            NoStateDb = true
        };
        using var buffer = new MemoryStream();
        using var writer = new StreamWriter(buffer, new UTF8Encoding(false), 1024, leaveOpen: true);
        var session = new ChatServiceSession(options, Stream.Null);
        var request = new SetProfileRequest {
            RequestId = "req_profile_set_nostate_alias",
            ProfileName = "plugin_only"
        };

        await InvokeHandleSetProfileAsync(session, writer, request);
        writer.Flush();
        buffer.Position = 0;

        using var document = await JsonDocument.ParseAsync(buffer);
        var response = JsonSerializer.Deserialize(document.RootElement.GetRawText(), ChatServiceJsonContext.Default.ChatServiceMessage);
        var ack = Assert.IsType<AckMessage>(response);

        Assert.True(ack.Ok);
        Assert.Equal("plugin-only", options.ProfileName);
        Assert.False(options.EnableBuiltInPackLoading);
        Assert.True(options.EnableDefaultPluginPaths);
    }

    private static async Task InvokeHandleListProfilesAsync(ChatServiceSession session, StreamWriter writer, ListProfilesRequest request) {
        var method = typeof(ChatServiceSession).GetMethod("HandleListProfilesAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task>(method!.Invoke(session, new object?[] { writer, request, CancellationToken.None }));
        await task;
    }

    private static async Task InvokeHandleSetProfileAsync(ChatServiceSession session, StreamWriter writer, SetProfileRequest request) {
        var method = typeof(ChatServiceSession).GetMethod("HandleSetProfileAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task>(method!.Invoke(session, new object?[] { writer, request, CancellationToken.None }));
        await task;
    }

    private static async Task InvokeHandleApplyRuntimeSettingsAsync(ChatServiceSession session, StreamWriter writer, ApplyRuntimeSettingsRequest request) {
        var method = typeof(ChatServiceSession).GetMethod("HandleApplyRuntimeSettingsAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var task = Assert.IsAssignableFrom<Task>(method!.Invoke(session, new object?[] { writer, request, CancellationToken.None }));
        await task;
    }

    private static string CreateTempProfileDbPath() {
        return TempPathTestHelper.CreateTempFilePath("ix-chat-service-profile-preset-tests", ".db");
    }

    private static void SeedProfile(string dbPath, string profileName, string model, bool enableBuiltInPackLoading, bool enableDefaultPluginPaths) {
        using var store = new SqliteServiceProfileStore(dbPath);
        var profile = new ServiceProfile {
            Model = model,
            EnableBuiltInPackLoading = enableBuiltInPackLoading,
            EnableDefaultPluginPaths = enableDefaultPluginPaths
        };
        store.UpsertAsync(profileName, profile, CancellationToken.None).GetAwaiter().GetResult();
    }

}
