using System.Net;
using System.Net.Http.Json;
using FinanceManagerBackend.API.Domain.Entities;
using FinanceManagerBackend.API.Infrastructure;
using Npgsql;
using Xunit;

namespace FinanceManagerBackend.IntegrationTests;

public class AccountDeletionTests(ApiFixture api) : IClassFixture<ApiFixture>
{
    private const string Accounts = "/api/v1/account";
    private const string Transactions = "/api/v1/transaction";
    private record AccountState(decimal Balance, string Status, DateTimeOffset UpdatedAt);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExpenseAndDeletion_RespectLockOrder(bool hasHistory, bool deleteFirst)
    {
        var id = await CreateAccount();
        if (hasHistory)
        {
            using var seed = await api.Client.PostAsJsonAsync(Transactions, Expense(id));
            Assert.Equal(HttpStatusCode.Created, seed.StatusCode);
        }

        var expense = Expense(id);
        Task<HttpResponseMessage> Post() => Send(HttpMethod.Post, Transactions, expense);
        Task<HttpResponseMessage> Delete() => Send(HttpMethod.Delete, $"{Accounts}/{id}");

        var (first, second) = deleteFirst
            ? await Race(id, Delete, Post)
            : await Race(id, Post, Delete);
        using var deleted = deleteFirst ? first : second;
        using var posted = deleteFirst ? second : first;
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(deleteFirst ? HttpStatusCode.BadRequest : HttpStatusCode.Created, posted.StatusCode);

        using var operation = await api.Client.GetAsync($"{Transactions}/{expense.Id}");
        Assert.Equal(deleteFirst ? HttpStatusCode.NotFound : HttpStatusCode.OK, operation.StatusCode);
        if (deleteFirst && !hasHistory)
        {
            using var missing = await api.Client.GetAsync($"{Accounts}/{id}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            return;
        }

        var account = await api.Client.GetFromJsonAsync<AccountState>($"{Accounts}/{id}");
        var history = await api.Client.GetFromJsonAsync<Transaction[]>($"{Transactions}/{id}/period");
        Assert.Equal("Deleted", account!.Status);
        Assert.Equal(hasHistory && !deleteFirst ? 2 : 1, history!.Length);
        Assert.Equal(100m - history.Sum(x => x.Amount), account.Balance);
        if (!deleteFirst)
        {
            using var replay = await api.Client.PostAsJsonAsync(Transactions, expense);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        }

        using var repeat = await api.Client.DeleteAsync($"{Accounts}/{id}");
        Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
        Assert.Equal(account, await api.Client.GetFromJsonAsync<AccountState>($"{Accounts}/{id}"));
    }

    [Fact]
    public async Task ParallelDeletesOfEmptyAccount_BothSucceedWithoutKeys()
    {
        var id = await CreateAccount();
        Task<HttpResponseMessage> Delete() => api.Client.DeleteAsync($"{Accounts}/{id}");
        var (first, second) = await Race(id, Delete, Delete);
        using (first)
        using (second)
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
        }
    }

    [Fact]
    public async Task ParallelDeletesWithIndependentKeys_AllSucceed()
    {
        var id = await CreateAccount();
        var requests = Enumerable.Range(0, 12).Select(_ => Send(HttpMethod.Delete, $"{Accounts}/{id}"));
        var results = await Task.WhenAll(requests);
        Assert.All(results, result =>
        {
            using (result)
                Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        });
        using var missing = await api.Client.GetAsync($"{Accounts}/{id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task AccountEditWaitingBehindDeletion_DoesNotReactivateAccount()
    {
        var id = await CreateAccount();
        using var seed = await api.Client.PostAsJsonAsync(Transactions, Expense(id));
        seed.EnsureSuccessStatusCode();
        var edit = new { name = "Edited", balance = 90m, currencyId = DbInitializer.RubCurrencyId };
        var (deleted, updated) = await Race(id,
            () => api.Client.DeleteAsync($"{Accounts}/{id}"),
            () => api.Client.PutAsJsonAsync($"{Accounts}/{id}", edit));
        using (deleted)
        using (updated)
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }

        var account = await api.Client.GetFromJsonAsync<AccountState>($"{Accounts}/{id}");
        Assert.Equal("Deleted", account!.Status);
        Assert.Equal(90m, account.Balance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovingExpenseToClosingAccount_IsAllOrNothing(bool deleteFirst)
    {
        var from = await CreateAccount();
        var to = await CreateAccount();
        var expense = Expense(from);
        using var seed = await api.Client.PostAsJsonAsync(Transactions, expense);
        seed.EnsureSuccessStatusCode();
        expense.AccountId = to;
        Task<HttpResponseMessage> Move() => Send(HttpMethod.Put, $"{Transactions}/{expense.Id}", expense);
        Task<HttpResponseMessage> Delete() => Send(HttpMethod.Delete, $"{Accounts}/{to}");

        var (first, second) = deleteFirst ? await Race(to, Delete, Move) : await Race(to, Move, Delete);
        using var deleted = deleteFirst ? first : second;
        using var moved = deleteFirst ? second : first;
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(deleteFirst ? HttpStatusCode.BadRequest : HttpStatusCode.OK, moved.StatusCode);
        var saved = await api.Client.GetFromJsonAsync<Transaction>($"{Transactions}/{expense.Id}");
        Assert.Equal(deleteFirst ? from : to, saved!.AccountId);
        var source = await api.Client.GetFromJsonAsync<AccountState>($"{Accounts}/{from}");
        Assert.Equal(deleteFirst ? 90m : 100m, source!.Balance);
        if (!deleteFirst)
        {
            var target = await api.Client.GetFromJsonAsync<AccountState>($"{Accounts}/{to}");
            Assert.Equal("Deleted", target!.Status);
            Assert.Equal(90m, target.Balance);
        }
        else
        {
            using var missing = await api.Client.GetAsync($"{Accounts}/{to}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    private async Task<Guid> CreateAccount()
    {
        var id = Guid.NewGuid();
        using var response = await api.Client.PostAsJsonAsync(Accounts,
            new { id, name = id.ToString(), balance = 100m, currencyId = DbInitializer.RubCurrencyId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return id;
    }

    private static Transaction Expense(Guid accountId) => new()
    {
        Id = Guid.NewGuid(), AccountId = accountId, Amount = 10m, DateTime = DateTimeOffset.UtcNow,
        CategoryId = Guid.Parse("99bd7e92-b0b2-428f-b461-7400ecf509d8") // Groceries
    };

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, Transaction? expense = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (expense != null)
            request.Content = JsonContent.Create(expense);
        return await api.Client.SendAsync(request);
    }

    // Queue both requests at the same row before releasing it. NO KEY UPDATE deliberately
    // allows FK checks so the pre-fix code can insert an expense before blocking on the balance.
    private async Task<(HttpResponseMessage, HttpResponseMessage)> Race(Guid id,
        Func<Task<HttpResponseMessage>> first, Func<Task<HttpResponseMessage>> second)
    {
        await using var db = api.CreateConnection();
        await db.OpenAsync();
        await using var gate = await db.BeginTransactionAsync();
        await using var hold = new NpgsqlCommand("SELECT id FROM accounts WHERE id = $1 FOR NO KEY UPDATE", db);
        hold.Parameters.AddWithValue(id);
        Assert.Equal(id, await hold.ExecuteScalarAsync());
        var a = first();
        await WaitForBlockedRequests(db, 1);
        var b = second();
        await WaitForBlockedRequests(db, 2);
        await gate.CommitAsync();
        return (await a, await b);
    }

    private static async Task WaitForBlockedRequests(NpgsqlConnection db, int count)
    {
        // Each test runs alone in the fixture's dedicated PostgreSQL instance.
        await using var query = new NpgsqlCommand("SELECT count(DISTINCT pid) FROM pg_locks WHERE NOT granted", db);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while ((long)(await query.ExecuteScalarAsync(timeout.Token))! < count)
            await Task.Delay(10, timeout.Token);
    }
}
