using System.Net.Http.Headers;
using System.Net.Http.Json;
using FinanceManagerBackend.API.Models.Users;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Xunit;

namespace FinanceManagerBackend.IntegrationTests;

public sealed class ApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder().WithImage("postgres:16").Build();
    private readonly RedisContainer _redis = new RedisBuilder().WithImage("redis:7.4-alpine").Build();
    private readonly WebApplicationFactory<Program> _factory = new();
    private readonly Dictionary<string, string?> _originalEnvironment = new();

    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

        // The API reads database settings directly from the test process environment.
        var db = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString());
        Set("POSTGRES_HOST", db.Host);
        Set("POSTGRES_PORT", db.Port.ToString());
        Set("POSTGRES_DB", db.Database);
        Set("POSTGRES_USER", db.Username);
        Set("POSTGRES_PASSWORD", db.Password);
        Set("REDIS_HOST", _redis.Hostname);
        Set("REDIS_PORT", _redis.GetMappedPublicPort(6379).ToString());
        Set("REDIS_PASSWORD", null);
        Set("Auth__SecretKey", Guid.NewGuid().ToString("N"));

        Client = _factory.CreateClient();
        using var response = await Client.PostAsJsonAsync("/api/v1/auth/register",
            new { name = Guid.NewGuid().ToString(), password = Guid.NewGuid().ToString() });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
    }

    public NpgsqlConnection CreateConnection() => new(_postgres.GetConnectionString());

    private void Set(string name, string? value)
    {
        _originalEnvironment[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        foreach (var (name, value) in _originalEnvironment)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask());
    }
}
