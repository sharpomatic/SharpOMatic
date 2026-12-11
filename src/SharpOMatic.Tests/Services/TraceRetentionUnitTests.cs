namespace SharpOMatic.Tests.Services;

public sealed class TraceRetentionUnitTests
{
    [Fact]
    public async Task Retention_setting_is_seeded_at_startup_as_an_editable_integer_defaulting_to_fourteen_days()
    {
        var repository = new TestRepositoryService();

        await CreateHostedService(repository).CheckSettings();

        var setting = await repository.GetSetting("TraceRetentionDays");
        Assert.NotNull(setting);
        Assert.Equal("Trace Retention (days)", setting.DisplayName);
        Assert.Equal(SettingType.Integer, setting.SettingType);
        Assert.True(setting.UserEditable);
        Assert.Equal(14, setting.ValueInteger);
    }

    [Fact]
    public async Task Startup_does_not_overwrite_an_edited_retention_setting()
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateSetting(3));

        await CreateHostedService(repository).CheckSettings();

        Assert.Equal(3, (await repository.GetSetting("TraceRetentionDays"))?.ValueInteger);
    }

    [Fact]
    public async Task Records_older_than_the_default_are_removed_when_no_setting_exists()
    {
        var repository = new TestRepositoryService();
        var (oldTrace, oldInformation) = await AddRecords(repository, DateTime.Now.AddDays(-15));
        var (recentTrace, recentInformation) = await AddRecords(repository, DateTime.Now.AddDays(-13));

        await PruneTraceHistory(repository);

        AssertRemoved(repository, oldTrace, oldInformation);
        AssertKept(repository, recentTrace, recentInformation);
    }

    [Fact]
    public async Task Records_older_than_the_configured_days_are_removed()
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateSetting(2));
        var (oldTrace, oldInformation) = await AddRecords(repository, DateTime.Now.AddDays(-3));
        var (recentTrace, recentInformation) = await AddRecords(repository, DateTime.Now.AddDays(-1));

        await PruneTraceHistory(repository);

        AssertRemoved(repository, oldTrace, oldInformation);
        AssertKept(repository, recentTrace, recentInformation);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Zero_or_negative_days_keeps_records_indefinitely(int days)
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateSetting(days));
        var (trace, information) = await AddRecords(repository, DateTime.Now.AddDays(-4000));

        await PruneTraceHistory(repository);

        AssertKept(repository, trace, information);
    }

    [Fact]
    public async Task Retention_beyond_the_supported_date_range_removes_nothing_and_does_not_throw()
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateSetting(int.MaxValue));
        var (trace, information) = await AddRecords(repository, DateTime.Now.AddDays(-4000));

        await PruneTraceHistory(repository);

        AssertKept(repository, trace, information);
    }

    [Fact]
    public async Task Finishing_a_run_removes_old_records_from_earlier_runs()
    {
        var workflow = new WorkflowBuilder().WithName("Retention").AddStart().AddEnd().Connect("start", "end").Build();
        using var provider = WorkflowRunner.BuildProvider();
        var repository = (TestRepositoryService)provider.GetRequiredService<IRepositoryService>();
        var (oldTrace, oldInformation) = await AddRecords(repository, DateTime.Now.AddDays(-15));
        var oldRun = await AddRun(repository, DateTime.Now.AddDays(-15));
        await repository.UpsertWorkflow(workflow);

        var run = await RunWorkflow(provider, workflow.Id);

        Assert.Equal(RunStatus.Success, run.RunStatus);

        // The run is reported complete before the engine prunes, so wait for the cleanup to land
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (((await repository.GetRunTraces(oldTrace.RunId)).Count > 0 || oldRun.InputContext is not null) && DateTime.UtcNow < deadline)
            await Task.Delay(25);

        AssertRemoved(repository, oldTrace, oldInformation);
        Assert.Null(oldRun.InputContext);
        Assert.Null(oldRun.OutputContext);
        Assert.NotEmpty(await repository.GetRunTraces(run.RunId));
        Assert.NotNull(await repository.GetRun(run.RunId));
    }

    [Fact]
    public async Task Sqlite_repository_deletes_only_records_created_before_the_cutoff()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var repository = await CreateSqliteRepository(connection);
        var workflow = await AddWorkflow(repository);
        var run = await AddRun(repository, DateTime.Now, workflow.Id);

        var (oldTrace, oldInformation) = await AddRecords(repository, DateTime.Now.AddDays(-20), run);
        var (recentTrace, recentInformation) = await AddRecords(repository, DateTime.Now.AddDays(-1), run);

        Assert.True(await repository.PruneRunDiagnostics(DateTime.Now.AddDays(-14), 100, TimeSpan.FromMinutes(1)));

        var traceIds = (await repository.GetRunTraces(run.RunId)).Select(t => t.TraceId).ToList();
        var informationIds = (await repository.GetRunInformations(run.RunId)).Select(i => i.InformationId).ToList();
        Assert.DoesNotContain(oldTrace.TraceId, traceIds);
        Assert.DoesNotContain(oldInformation.InformationId, informationIds);
        Assert.Contains(recentTrace.TraceId, traceIds);
        Assert.Contains(recentInformation.InformationId, informationIds);
    }

    [Fact]
    public async Task Run_contexts_older_than_the_retention_are_cleared_but_the_run_is_kept()
    {
        var repository = new TestRepositoryService();
        var oldRun = await AddRun(repository, DateTime.Now.AddDays(-15));
        var recentRun = await AddRun(repository, DateTime.Now.AddDays(-13));

        await PruneTraceHistory(repository);

        var prunedRun = await repository.GetRun(oldRun.RunId);
        Assert.NotNull(prunedRun);
        Assert.Null(prunedRun.InputContext);
        Assert.Null(prunedRun.OutputContext);
        Assert.Equal(RunStatus.Success, prunedRun.RunStatus);
        Assert.Equal("done", prunedRun.Message);

        var keptRun = await repository.GetRun(recentRun.RunId);
        Assert.NotNull(keptRun);
        Assert.NotNull(keptRun.InputContext);
        Assert.NotNull(keptRun.OutputContext);
    }

    [Fact]
    public async Task Zero_days_leaves_run_contexts_alone()
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateSetting(0));
        var run = await AddRun(repository, DateTime.Now.AddDays(-400));

        await PruneTraceHistory(repository);

        var kept = await repository.GetRun(run.RunId);
        Assert.NotNull(kept?.InputContext);
        Assert.NotNull(kept?.OutputContext);
    }

    [Fact]
    public async Task Sqlite_repository_clears_old_run_contexts_without_touching_other_run_columns()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var repository = await CreateSqliteRepository(connection);
        var workflow = await AddWorkflow(repository);
        var oldRun = await AddRun(repository, DateTime.Now.AddDays(-20), workflow.Id);
        var recentRun = await AddRun(repository, DateTime.Now.AddDays(-1), workflow.Id);

        Assert.True(await repository.PruneRunDiagnostics(DateTime.Now.AddDays(-14), 100, TimeSpan.FromMinutes(1)));

        var pruned = await repository.GetRun(oldRun.RunId);
        Assert.NotNull(pruned);
        Assert.Null(pruned.InputContext);
        Assert.Null(pruned.OutputContext);
        Assert.Equal("done", pruned.Message);
        Assert.Equal(RunStatus.Success, pruned.RunStatus);

        var kept = await repository.GetRun(recentRun.RunId);
        Assert.NotNull(kept?.InputContext);
        Assert.NotNull(kept?.OutputContext);
    }

    [Fact]
    public async Task Sqlite_repository_removes_a_backlog_larger_than_one_batch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var repository = await CreateSqliteRepository(connection);
        var workflow = await AddWorkflow(repository);
        var oldRuns = await AddRuns(repository, DateTime.Now.AddDays(-20), workflow.Id, 5);
        var recentRun = await AddRun(repository, DateTime.Now.AddDays(-1), workflow.Id);
        await AddRecordsForRuns(repository, DateTime.Now.AddDays(-20), oldRuns);
        var (recentTrace, recentInformation) = await AddRecords(repository, DateTime.Now.AddDays(-1), recentRun);

        Assert.True(await repository.PruneRunDiagnostics(DateTime.Now.AddDays(-14), 2, TimeSpan.FromMinutes(1)));

        await AssertOnlyRecentRemain(repository, oldRuns, recentRun, recentTrace, recentInformation);
    }

    [Fact]
    public async Task Sqlite_repository_stops_at_the_time_limit_keeps_what_it_removed_and_the_next_prune_continues()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var repository = await CreateSqliteRepository(connection);
        var workflow = await AddWorkflow(repository);
        var oldRuns = await AddRuns(repository, DateTime.Now.AddDays(-20), workflow.Id, 5);
        var recentRun = await AddRun(repository, DateTime.Now.AddDays(-1), workflow.Id);
        await AddRecordsForRuns(repository, DateTime.Now.AddDays(-20), oldRuns);
        var (recentTrace, recentInformation) = await AddRecords(repository, DateTime.Now.AddDays(-1), recentRun);

        // A zero time limit allows exactly one batch that removes something, so each prune removes one batch
        Assert.False(await repository.PruneRunDiagnostics(DateTime.Now.AddDays(-14), 2, TimeSpan.Zero));
        Assert.Equal(3, await CountOldInformations(repository, oldRuns));

        var prunes = 1;
        while (!await repository.PruneRunDiagnostics(DateTime.Now.AddDays(-14), 2, TimeSpan.Zero))
        {
            prunes++;
            Assert.True(prunes < 20, "The backlog did not drain over successive prunes");
        }

        await AssertOnlyRecentRemain(repository, oldRuns, recentRun, recentTrace, recentInformation);
    }

    private static async Task<List<Run>> AddRuns(IRepositoryService repository, DateTime created, Guid workflowId, int count)
    {
        var runs = new List<Run>();
        for (var index = 0; index < count; index++)
            runs.Add(await AddRun(repository, created, workflowId));

        return runs;
    }

    private static async Task AddRecordsForRuns(IRepositoryService repository, DateTime created, List<Run> runs)
    {
        foreach (var run in runs)
            await AddRecords(repository, created, run);
    }

    private static async Task<int> CountOldInformations(IRepositoryService repository, List<Run> oldRuns)
    {
        var count = 0;
        foreach (var run in oldRuns)
            count += (await repository.GetRunInformations(run.RunId)).Count;

        return count;
    }

    private static async Task AssertOnlyRecentRemain(IRepositoryService repository, List<Run> oldRuns, Run recentRun, Trace recentTrace, Information recentInformation)
    {
        foreach (var oldRun in oldRuns)
        {
            Assert.Empty(await repository.GetRunTraces(oldRun.RunId));
            Assert.Empty(await repository.GetRunInformations(oldRun.RunId));

            var pruned = await repository.GetRun(oldRun.RunId);
            Assert.NotNull(pruned);
            Assert.Null(pruned.InputContext);
            Assert.Null(pruned.OutputContext);
        }

        Assert.Contains(await repository.GetRunTraces(recentRun.RunId), t => t.TraceId == recentTrace.TraceId);
        Assert.Contains(await repository.GetRunInformations(recentRun.RunId), i => i.InformationId == recentInformation.InformationId);

        var kept = await repository.GetRun(recentRun.RunId);
        Assert.NotNull(kept?.InputContext);
        Assert.NotNull(kept?.OutputContext);
    }

    private static async Task<RepositoryService> CreateSqliteRepository(SqliteConnection connection)
    {
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<SharpOMaticDbContext>().UseSqlite(connection).Options;
        await using (var dbContext = new SharpOMaticDbContext(options, Options.Create(new SharpOMaticDbOptions())))
            await dbContext.Database.EnsureCreatedAsync();

        return new RepositoryService(new TestDbContextFactory(options));
    }

    private static async Task<WorkflowEntity> AddWorkflow(IRepositoryService repository)
    {
        var workflow = new WorkflowBuilder().WithName("Retention").AddStart().AddEnd().Connect("start", "end").Build();
        await repository.UpsertWorkflow(workflow);
        return workflow;
    }

    private static async Task<Run> AddRun(IRepositoryService repository, DateTime created, Guid? workflowId = null)
    {
        var run = new Run
        {
            RunId = Guid.NewGuid(),
            WorkflowId = workflowId ?? Guid.NewGuid(),
            Created = created,
            RunStatus = RunStatus.Success,
            InputContext = "{\"in\":1}",
            OutputContext = "{\"out\":2}",
            Message = "done",
        };

        await repository.UpsertRun(run);
        return run;
    }

    private static Task PruneTraceHistory(IRepositoryService repository) => new NodeExecutionService(Mock.Of<INodeQueueService>(), Mock.Of<IRunNodeFactory>()).PruneTraceHistory(repository);

    private static void AssertRemoved(TestRepositoryService repository, Trace trace, Information information)
    {
        Assert.DoesNotContain(repository.GetRunTraces(trace.RunId).Result, t => t.TraceId == trace.TraceId);
        Assert.DoesNotContain(repository.GetRunInformations(information.RunId).Result, i => i.InformationId == information.InformationId);
    }

    private static void AssertKept(TestRepositoryService repository, Trace trace, Information information)
    {
        Assert.Contains(repository.GetRunTraces(trace.RunId).Result, t => t.TraceId == trace.TraceId);
        Assert.Contains(repository.GetRunInformations(information.RunId).Result, i => i.InformationId == information.InformationId);
    }

    private static async Task<(Trace, Information)> AddRecords(IRepositoryService repository, DateTime created, Run? run = null)
    {
        var runId = run?.RunId ?? Guid.NewGuid();
        var workflowId = run?.WorkflowId ?? Guid.NewGuid();

        var trace = new Trace
        {
            TraceId = Guid.NewGuid(),
            RunId = runId,
            WorkflowId = workflowId,
            NodeEntityId = Guid.NewGuid(),
            ParentTraceId = null,
            ThreadId = 1,
            Created = created,
            NodeType = NodeType.Start,
            NodeStatus = NodeStatus.Success,
            Title = "Start",
        };
        var information = new Information
        {
            InformationId = Guid.NewGuid(),
            TraceId = trace.TraceId,
            RunId = runId,
            Created = created,
            InformationType = InformationType.Debug,
            Text = "debug",
        };

        await repository.UpsertTrace(trace);
        await repository.UpsertInformations([information]);
        return (trace, information);
    }

    private static Setting CreateSetting(int days)
    {
        return new Setting
        {
            SettingId = Guid.NewGuid(),
            Name = "TraceRetentionDays",
            DisplayName = "Trace Retention (days)",
            SettingType = SettingType.Integer,
            UserEditable = true,
            ValueInteger = days,
        };
    }

    private static HostedNodeExecutionService CreateHostedService(IRepositoryService repository)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        var provider = services.BuildServiceProvider();
        return new HostedNodeExecutionService(provider.GetRequiredService<IServiceScopeFactory>(), Mock.Of<INodeExecutionService>());
    }

    private static async Task<Run> RunWorkflow(ServiceProvider provider, Guid workflowId)
    {
        using var cts = new CancellationTokenSource();
        var executionService = provider.GetRequiredService<INodeExecutionService>();
        var queueTask = executionService.RunQueueAsync(cts.Token);

        try
        {
            await using var scope = provider.CreateAsyncScope();
            var engine = scope.ServiceProvider.GetRequiredService<IEngineService>();
            return await engine.StartWorkflowRunAndWait(workflowId, []);
        }
        finally
        {
            cts.Cancel();
            await queueTask;
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<SharpOMaticDbContext> options) : IDbContextFactory<SharpOMaticDbContext>
    {
        public SharpOMaticDbContext CreateDbContext() => new(options, Options.Create(new SharpOMaticDbOptions()));
    }
}
