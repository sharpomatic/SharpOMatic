#pragma warning disable OPENAI001, MAAI001
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OpenAI;
using OpenAI.Responses;

namespace SharpOMatic.Tests.Workflows;

public sealed class ModelCallTimeoutUnitTests
{
    [Fact]
    public void Node_without_a_timeout_omits_the_property_and_reads_back_as_null()
    {
        var workflow = CreateWorkflow(timeoutSeconds: null);

        var json = WorkflowSnapshotSerializer.SerializeWorkflow(workflow);

        Assert.DoesNotContain("timeoutSeconds", json, StringComparison.OrdinalIgnoreCase);
        var node = Assert.IsType<ModelCallNodeEntity>(WorkflowSnapshotSerializer.DeserializeWorkflow(json).Nodes.Single(item => item.Title == "model"));
        Assert.Null(node.TimeoutSeconds);
    }

    [Fact]
    public void Node_timeout_round_trips_through_the_workflow_snapshot()
    {
        var workflow = CreateWorkflow(timeoutSeconds: 45);

        var json = WorkflowSnapshotSerializer.SerializeWorkflow(workflow);

        Assert.Contains("\"timeoutSeconds\":45", json.Replace(" ", string.Empty), StringComparison.Ordinal);
        var node = Assert.IsType<ModelCallNodeEntity>(WorkflowSnapshotSerializer.DeserializeWorkflow(json).Nodes.Single(item => item.Title == "model"));
        Assert.Equal(45, node.TimeoutSeconds);
    }

    [Theory]
    [InlineData(null, null, 600)]
    [InlineData(null, 30, 30)]
    [InlineData(5, 30, 5)]
    [InlineData(5, null, 5)]
    public async Task Node_timeout_overrides_the_stored_setting(int? nodeSeconds, int? settingSeconds, int expectedSeconds)
    {
        var repository = new TestRepositoryService();
        if (settingSeconds is { } stored)
            await repository.UpsertSetting(CreateTimeoutSetting(stored));

        var settings = await BaseModelCaller.ResolveClientSettingsAsync(repository, GetNode(CreateWorkflow(nodeSeconds)));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), settings.Timeout);
    }

    [Fact]
    public async Task Setting_row_without_a_value_uses_the_ten_minute_default()
    {
        var repository = new TestRepositoryService();
        var setting = CreateTimeoutSetting(30);
        setting.ValueInteger = null;
        await repository.UpsertSetting(setting);

        var settings = await BaseModelCaller.ResolveClientSettingsAsync(repository, GetNode(CreateWorkflow(timeoutSeconds: null)));

        Assert.Equal(TimeSpan.FromMinutes(10), settings.Timeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Node_timeout_must_be_greater_than_zero(int seconds)
    {
        await Assert.ThrowsAsync<SharpOMaticException>(() => BaseModelCaller.ResolveClientSettingsAsync(new TestRepositoryService(), GetNode(CreateWorkflow(seconds))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Stored_timeout_must_be_greater_than_zero(int seconds)
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateTimeoutSetting(seconds));

        await Assert.ThrowsAsync<SharpOMaticException>(() => BaseModelCaller.ResolveClientSettingsAsync(repository, GetNode(CreateWorkflow(timeoutSeconds: null))));
    }

    [Fact]
    public async Task Timeout_setting_is_seeded_at_startup_as_an_editable_integer()
    {
        var repository = new TestRepositoryService();

        await CreateHostedService(repository).CheckSettings();

        var setting = await repository.GetSetting("ModelCallTimeoutSeconds");
        Assert.NotNull(setting);
        Assert.Equal("Model Timeout (s)", setting.DisplayName);
        Assert.Equal(SettingType.Integer, setting.SettingType);
        Assert.True(setting.UserEditable);
        Assert.Equal(600, setting.ValueInteger);
    }

    [Fact]
    public async Task Startup_does_not_overwrite_an_edited_timeout_setting()
    {
        var repository = new TestRepositoryService();
        await repository.UpsertSetting(CreateTimeoutSetting(45));

        await CreateHostedService(repository).CheckSettings();

        Assert.Equal(45, (await repository.GetSetting("ModelCallTimeoutSeconds"))?.ValueInteger);
    }

    [Fact]
    public void Google_client_options_carry_the_timeout_in_milliseconds_and_no_sdk_retries()
    {
        var options = GoogleGenAIModelCaller.CreateHttpOptions(new ModelClientSettings(TimeSpan.FromSeconds(42)));

        Assert.Equal(42_000, options.Timeout);
        Assert.Null(options.RetryOptions);
    }

    [Fact]
    public void Google_client_timeout_is_clamped_to_the_largest_int()
    {
        var options = GoogleGenAIModelCaller.CreateHttpOptions(new ModelClientSettings(TimeSpan.FromDays(100)));

        Assert.Equal(int.MaxValue, options.Timeout);
    }

    [Fact]
    public void Pipeline_client_options_carry_the_timeout_and_a_retry_policy()
    {
        var options = new OpenAI.OpenAIClientOptions();

        OpenAIModelCaller.ApplyClientSettings(options, new ModelClientSettings(TimeSpan.FromSeconds(42)));

        Assert.Equal(TimeSpan.FromSeconds(42), options.NetworkTimeout);
        Assert.IsType<System.ClientModel.Primitives.ClientRetryPolicy>(options.RetryPolicy);
    }

    [Fact]
    public async Task Azure_client_gives_up_at_the_configured_timeout_with_a_single_try()
    {
        await using var server = new StalledServer();
        var caller = new AzureOpenAIModelCaller();

        (var client, var deployment) = caller.GetOpenAIResponseClient(
            CreateModel(("deployment_name", "gpt-test")),
            CreateModelConfig(),
            CreateAuthMode("api_key"),
            new() { ["endpoint"] = server.Url, ["api_key"] = "key" },
            new ModelClientSettings(TimeSpan.FromSeconds(1))
        );

        var stopwatch = Stopwatch.StartNew();
        var exception = await Record.ExceptionAsync(() => client.AsIChatClientWithStoredOutputDisabled(deployment).GetResponseAsync("hello"));
        stopwatch.Stop();

        // The SDK default is 100 seconds and 4 tries, so finishing quickly with one connection shows both settings applied.
        Assert.NotNull(exception);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(30));
        Assert.Equal(1, server.ConnectionCount);
        var failure = caller.ModelFallbackFailureOverride(exception) ?? ModelFallbackFailureClassifier.Classify(exception);
        Assert.Equal(ModelFallbackFailureCategory.Timeout, failure.Category);
    }

    private static WorkflowEntity CreateWorkflow(int? timeoutSeconds)
    {
        var workflow = new WorkflowBuilder().WithName("Timeout").AddStart().AddModelCall("model").AddEnd().Connect("start", "model").Connect("model", "end").Build();
        GetNode(workflow).TimeoutSeconds = timeoutSeconds;
        return workflow;
    }

    private static Setting CreateTimeoutSetting(int seconds)
    {
        return new Setting
        {
            SettingId = Guid.NewGuid(),
            Name = "ModelCallTimeoutSeconds",
            DisplayName = "Model Timeout (s)",
            SettingType = SettingType.Integer,
            UserEditable = true,
            ValueInteger = seconds,
        };
    }

    private static HostedNodeExecutionService CreateHostedService(IRepositoryService repository)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        var provider = services.BuildServiceProvider();
        return new HostedNodeExecutionService(provider.GetRequiredService<IServiceScopeFactory>(), Mock.Of<INodeExecutionService>());
    }

    private static ModelCallNodeEntity GetNode(WorkflowEntity workflow) => Assert.IsType<ModelCallNodeEntity>(workflow.Nodes.Single(item => item.Title == "model"));

    private static Model CreateModel(params (string Key, string Value)[] parameters)
    {
        return new Model
        {
            ModelId = Guid.NewGuid(),
            Version = 1,
            ConfigId = "test-model",
            ConnectorId = Guid.NewGuid(),
            Name = "Test model",
            Description = "",
            CustomCapabilities = [],
            ParameterValues = parameters.ToDictionary(parameter => parameter.Key, parameter => (string?)parameter.Value),
        };
    }

    private static ModelConfig CreateModelConfig()
    {
        return new ModelConfig
        {
            Version = 1,
            ConfigId = "test-model",
            DisplayName = "gpt-test",
            Description = "",
            ConnectorConfigId = "test-connector",
            IsCustom = false,
            Capabilities = [],
            ParameterFields = [],
        };
    }

    private static AuthenticationModeConfig CreateAuthMode(string id)
    {
        return new AuthenticationModeConfig
        {
            Id = id,
            DisplayName = id,
            Kind = AuthenticationModeKind.ApiKey,
            IsDefault = true,
            Fields = [],
        };
    }

    // Accepts connections and never answers, like a provider that has stopped responding.
    private sealed class StalledServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];
        private readonly Task _accepting;
        private int _connections;

        public StalledServer()
        {
            _listener.Start();
            _accepting = Task.Run(AcceptAsync);
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public int ConnectionCount => Volatile.Read(ref _connections);

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_clients)
                        _clients.Add(client);

                    Interlocked.Increment(ref _connections);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                    client.Dispose();
            }

            await _accepting;
            _stop.Dispose();
        }
    }
}
