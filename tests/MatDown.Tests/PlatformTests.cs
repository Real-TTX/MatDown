using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MatDown.Platform;
using MatPlatform;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace MatDown.Tests;

/// <summary>The description of MatDown for the platform (contract 2): valid, what it consumes, its launcher, quick actions and widgets, the public address fixed by MAT_PUBLIC_URL.</summary>
public sealed class PlatformTests
{
    private static readonly string Web = Path.Combine(Root(), "src", "MatDown", "wwwroot");

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void The_definition_is_valid_with_the_icons_of_the_MatUi_sprite(string language)
    {
        var sprite = MatPlatformValidator.ReadSprite(Path.Combine(Web, "matui", "matui-icons.svg"));
        Assert.Empty(MatPlatformValidator.Validate(MatPlatformBuilder.Build(MatDownPlatform.Describe, language), sprite));
        Assert.Empty(MatPlatformValidator.Validate(MatPlatformBuilder.Build(o => MatDownPlatform.Describe(o, "https://down.example.com"), language), sprite));
    }

    [Fact]
    public void MatDown_consumes_sign_in_and_mail_and_contributes_a_launcher_and_widgets()
    {
        var definition = MatPlatformBuilder.Build(MatDownPlatform.Describe, "en");
        Assert.Equal(MatApiDefinition.ContractVersion, definition.Contract);
        Assert.Empty(definition.Provides);
        Assert.Equal([MatCapabilities.IdentityOidc, MatCapabilities.MailSmtp], definition.Consumes.Select(c => c.Capability));
        Assert.All(definition.Consumes, c => Assert.True(c.Optional));

        var contributes = definition.Contributes!;
        var launcher = Assert.Single(contributes.Launchers);
        Assert.Equal(("downloads", "/Dashboard"), (launcher.Id, launcher.Url));
        Assert.True(File.Exists(Path.Combine(Web, launcher.Icon.TrimStart('/'))), launcher.Icon);
        Assert.Equal(["/Downloads/Add", "/Downloads", "/Search", "/Library"], contributes.QuickActions.Select(q => q.Url));
        Assert.Equal(["queue", "library"], contributes.Widgets.Select(w => w.Id));

        Assert.Contains(definition.Actions, a => a.Id == "openConnections" && a.Url == "/Admin/Connections");
        Assert.Contains(definition.Actions, a => a.Id == "pauseQueue");
        Assert.Contains(definition.Actions, a => a.Id == "resumeQueue");
    }

    [Fact]
    public void MAT_PUBLIC_URL_fixes_the_public_address()
    {
        Assert.Null(MatPlatformBuilder.Build(MatDownPlatform.Describe, "en").Configure.Single(f => f.Key == "publicUrl").Fixed);
        var field = MatPlatformBuilder.Build(o => MatDownPlatform.Describe(o, "https://down.example.com"), "en").Configure.Single(f => f.Key == "publicUrl");
        Assert.True(field.Fixed);
        Assert.Contains("MAT_PUBLIC_URL", field.Hint, StringComparison.Ordinal);
    }

    internal static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MatDown.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("MatDown.slnx not found.");
    }
}

/// <summary>MatDown in memory with the variables of a broker: the platform endpoints, the fixed public address, the queue actions.</summary>
public sealed class PlatformAppTests : IAsyncLifetime
{
    private const string ApiKey = "test-api-key-0123456789";
    private TestDatabase? _database;
    private WebApplicationFactory<Program>? _factory;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "matdown-tests", Guid.NewGuid().ToString("N")[..12]);

    public async Task InitializeAsync()
    {
        if (TestDatabase.Admin is null)
        {
            return;
        }

        _database = await TestDatabase.CreateAsync();
        Directory.CreateDirectory(_data);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            web.UseSetting("ConnectionStrings:Default", _database.Db.Database.GetConnectionString());
            web.UseSetting("DataDirectory", _data);
            web.UseSetting("Logging:LogLevel:Default", "Warning");
            web.UseSetting("MAT_API_KEY", ApiKey);
            web.UseSetting("MAT_PUBLIC_URL", "https://down.example.com/");
        });
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_database is not null)
        {
            await _database.DisposeAsync();
        }

        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private HttpClient Api()
    {
        var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Api-Key", ApiKey);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        return client;
    }

    [DbFact]
    public async Task The_variables_of_a_broker_fix_the_public_address()
    {
        using var api = Api();
        var definition = await api.GetFromJsonAsync<JsonElement>("/api");
        Assert.Equal(2, definition.GetProperty("contract").GetInt32());
        Assert.Equal("downloads", definition.GetProperty("contributes").GetProperty("launchers")[0].GetProperty("id").GetString());
        var publicUrl = definition.GetProperty("configure").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "publicUrl");
        Assert.True(publicUrl.GetProperty("fixed").GetBoolean());

        var values = (await api.GetFromJsonAsync<JsonElement>("/api/configure")).GetProperty("values");
        Assert.Equal("https://down.example.com", values.GetProperty("publicUrl").GetString());
        var refused = await api.PutAsync("/api/configure", new StringContent("""{"values":{"publicUrl":"https://other.example.com"}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [DbFact]
    public async Task The_queue_can_be_paused_and_resumed_and_the_speed_limit_set_through_the_platform()
    {
        using var api = Api();
        var paused = await api.PostAsync("/api/actions/pauseQueue", null);
        Assert.True(paused.IsSuccessStatusCode, await paused.Content.ReadAsStringAsync());
        var state = await api.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal("Paused", state.GetProperty("values").GetProperty("paused").GetProperty("text").GetString());

        Assert.True((await api.PostAsync("/api/actions/resumeQueue", null)).IsSuccessStatusCode);
        var limit = await api.PutAsync("/api/configure", new StringContent("""{"values":{"speedLimitKbps":2048}}""", Encoding.UTF8, "application/json"));
        Assert.True(limit.IsSuccessStatusCode, await limit.Content.ReadAsStringAsync());
        var values = (await api.GetFromJsonAsync<JsonElement>("/api/configure")).GetProperty("values");
        Assert.Equal(2048, values.GetProperty("speedLimitKbps").GetInt32());
    }

    [DbFact]
    public async Task The_health_names_the_database_the_files_and_the_space()
    {
        using var api = Api();
        var health = await api.GetFromJsonAsync<JsonElement>("/api/health");
        var names = health.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Contains("database", names);
        Assert.Contains("files", names);
        Assert.Contains("space", names);
    }
}
