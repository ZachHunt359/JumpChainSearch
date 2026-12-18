using System.Reflection;
using JumpChainSearch.Data;
using JumpChainSearch.Extensions;
using JumpChainSearch.Models;
using JumpChainSearch.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JumpChainSearch.Tests;

public sealed class DuplicateMergeJobTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergesHealthyDuplicateWithoutStealingItsUniqueFileId(bool includeDeadPrimarySource)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(cancellationToken);
        var services = new ServiceCollection();
        services.AddDbContext<JumpChainDbContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IDocumentCountService, DocumentCountService>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<JumpChainDbContext>();
        await context.Database.EnsureCreatedAsync(cancellationToken);

        var primary = new JumpDocument
        {
            Name = "Duplicate document", GoogleDriveFileId = "original", MimeType = "application/pdf"
        };
        primary.Tags.Add(new DocumentTag { TagName = "Dead Link", TagCategory = "Status" });
        if (includeDeadPrimarySource)
            primary.Urls.Add(new DocumentUrl { GoogleDriveFileId = "original", IsDead = true });
        context.Add(primary);
        await context.SaveChangesAsync(cancellationToken);
        var duplicate = new JumpDocument
        {
            Name = primary.Name, GoogleDriveFileId = "healthy-copy", MimeType = primary.MimeType,
            SourceDrive = "New Drive",
            WebViewLink = "https://drive.google.com/file/d/healthy-copy/view"
        };
        duplicate.Tags.Add(new DocumentTag { TagName = "New Drive", TagCategory = "Drive" });
        context.Add(duplicate);
        await context.SaveChangesAsync(cancellationToken);
        var primaryId = primary.Id;
        context.ChangeTracker.Clear();

        var result = await (Task<IResult>)typeof(DatabaseManagementEndpoints)
            .GetMethod("MergeDuplicatesCore", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object?[]
            {
                context, provider.GetRequiredService<IDocumentCountService>(), new HealthyCopyService(), null
            })!;

        Assert.Equal(200, Status(result));
        context.ChangeTracker.Clear();
        var merged = await context.JumpDocuments.Include(document => document.Urls)
            .Include(document => document.Tags).SingleAsync(cancellationToken);
        Assert.Equal(primaryId, merged.Id);
        Assert.Equal("original", merged.GoogleDriveFileId);
        Assert.Equal("New Drive", merged.SourceDrive);
        Assert.Equal("https://drive.google.com/file/d/healthy-copy/view", merged.WebViewLink);
        Assert.Contains(merged.Urls, source => source.GoogleDriveFileId == "healthy-copy" && !source.IsDead);
        Assert.Equal(includeDeadPrimarySource ? 2 : 1, merged.Urls.Count);
        Assert.Contains(merged.Tags, tag => tag.TagName == "New Drive");
        Assert.DoesNotContain(merged.Tags, tag => tag.TagName == "Dead Link");
    }

    [Fact]
    public async Task AcceptsImmediatelyPollsAndReleasesCoordinatorAfterSuccessOrFailure()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        services.AddDbContext<JumpChainDbContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IDocumentCountService, DocumentCountService>();
        services.AddSingleton<IDocumentLinkHealthService, UnusedHealthService>();
        await using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<JumpChainDbContext>()
                .Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var coordinator = new DriveScanCoordinator();
        using var gate = new ManualResetEventSlim();
        var scopeFactory = new GatedScopeFactory(provider.GetRequiredService<IServiceScopeFactory>(), gate);
        Assert.Equal(400, Status(Start(scopeFactory, coordinator, -1)));
        Assert.Equal(404, Status(Poll(Guid.NewGuid())));
        Assert.True(coordinator.TryAcquire("test scan", out var scanLease));
        using (scanLease)
            Assert.Equal(409, Status(Start(scopeFactory, coordinator)));

        var accepted = Start(scopeFactory, coordinator);
        var task = CurrentTask();
        try
        {
            Assert.Equal(202, Status(accepted));
            var value = Assert.IsAssignableFrom<IValueHttpResult>(accepted).Value!;
            var jobId = (Guid)value.GetType().GetProperty("jobId")!.GetValue(value)!;
            Assert.Equal(202, Status(Poll(jobId)));
            Assert.False(task.IsCompleted);
            Assert.Equal(409, Status(Start(scopeFactory, coordinator)));
            Assert.False(coordinator.TryAcquire("overlapping scan", out _));
            gate.Set();
            var completed = await task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Equal(200, Status(completed));
            Assert.Same(completed, Poll(jobId));
            Assert.Null(coordinator.ActiveOperation);
        }
        finally
        {
            gate.Set();
            await task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        }

        Assert.Equal(202, Status(Start(new FailingScopeFactory(), coordinator)));
        Assert.Equal(500, Status(await CurrentTask().WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken)));
        Assert.Null(coordinator.ActiveOperation);
        Assert.True(coordinator.TryAcquire("subsequent scan", out var nextLease));
        nextLease!.Dispose();
    }

    private static IResult Start(IServiceScopeFactory factory, DriveScanCoordinator coordinator, int? groupIndex = null) =>
        (IResult)typeof(DatabaseManagementEndpoints).GetMethod("MergeDuplicates", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object?[] { factory, coordinator, NullLoggerFactory.Instance, groupIndex })!;

    private static IResult Poll(Guid jobId) =>
        (IResult)typeof(DatabaseManagementEndpoints).GetMethod("GetDuplicateMergeStatus", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { jobId })!;

    private static Task<IResult> CurrentTask() =>
        (Task<IResult>)typeof(DatabaseManagementEndpoints).GetField("_duplicateMergeTask", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    private static int? Status(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode;

    private sealed class GatedScopeFactory(IServiceScopeFactory inner, ManualResetEventSlim gate) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            if (!gate.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Test gate timed out.");
            return inner.CreateScope();
        }
    }

    private sealed class FailingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("Simulated worker failure.");
    }

    private sealed class UnusedHealthService : IDocumentLinkHealthService
    {
        public Task<DocumentLinkVerificationResult> VerifyPublicLinkAsync(string fileId, string? resourceKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Empty database should not check remote links.");
    }

    private sealed class HealthyCopyService : IDocumentLinkHealthService
    {
        public Task<DocumentLinkVerificationResult> VerifyPublicLinkAsync(string fileId, string? resourceKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DocumentLinkVerificationResult(
                fileId == "original" ? DocumentLinkHealth.Dead : DocumentLinkHealth.Healthy, "Test verification"));
    }
}