namespace SharpOMatic.Engine.Interfaces;

public interface IRepositoryService
{
    // ------------------------------------------------
    // Workflow Operations
    // ------------------------------------------------
    Task<List<WorkflowSummary>> GetWorkflowSummaries();
    Task<int> GetWorkflowSummaryCount(string? search, Guid? folderId = null, bool topLevelOnly = false);
    Task<List<WorkflowSummary>> GetWorkflowSummaries(string? search, WorkflowSortField sortBy, SortDirection sortDirection, int skip, int take, Guid? folderId = null, bool topLevelOnly = false);
    Task<WorkflowSummary?> GetWorkflowSummaryByName(string name, string? folderName);
    Task<WorkflowEntity> GetWorkflow(Guid workflowId);
    Task UpsertWorkflow(WorkflowEntity workflow);
    Task DeleteWorkflow(Guid workflowId);
    Task<Guid> CopyWorkflow(Guid workflowId);
    Task MoveWorkflowToFolder(Guid workflowId, Guid? folderId);

    Task<WorkflowFolder> GetWorkflowFolder(Guid folderId);
    Task<WorkflowFolder?> GetWorkflowFolderByName(string name);
    Task<int> GetWorkflowFolderCount(string? search);
    Task<List<WorkflowFolder>> GetWorkflowFolders(string? search, SortDirection sortDirection, int skip, int take);
    Task<int> GetWorkflowFolderWorkflowCount(Guid folderId);
    Task UpsertWorkflowFolder(WorkflowFolder folder);
    Task DeleteWorkflowFolder(Guid folderId);

    // ------------------------------------------------
    // Conversation Operations
    // ------------------------------------------------
    Task<Conversation?> GetLatestConversationForWorkflow(Guid workflowId);
    Task<Conversation?> GetConversation(string conversationId);
    Task<int> GetWorkflowConversationCount(Guid workflowId);
    Task<List<Conversation>> GetWorkflowConversations(Guid workflowId, ConversationSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task UpsertConversation(Conversation conversation);
    Task<ConversationCheckpoint?> GetConversationCheckpoint(string conversationId);
    Task UpsertConversationCheckpoint(ConversationCheckpoint checkpoint);
    Task DeleteConversationCheckpoint(string conversationId);
    Task<List<Run>> GetConversationRuns(string conversationId, int skip = 0, int take = 0);
    Task PruneWorkflowConversations(Guid workflowId, int keepLatest);

    // ------------------------------------------------
    // Run Operations
    // ------------------------------------------------
    Task<Run?> GetRun(Guid runId);
    Task<Run?> GetLatestRunForWorkflow(Guid workflowId);
    Task<int> GetWorkflowRunCount(Guid workflowId);
    Task<List<Run>> GetWorkflowRuns(Guid workflowId, RunSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task UpsertRun(Run run);
    Task PruneWorkflowRuns(Guid workflowId, int keepLatest);

    // ------------------------------------------------
    // Trace Operations
    // ------------------------------------------------
    Task<List<Trace>> GetRunTraces(Guid runId);
    Task UpsertTrace(Trace trace);
    Task<bool> PruneRunDiagnostics(DateTime createdBefore, int batchSize, TimeSpan timeLimit);

    // ------------------------------------------------
    // Infomration Operations
    // ------------------------------------------------
    Task<List<Information>> GetRunInformations(Guid runId);
    Task UpsertInformations(List<Information> informations);

    // ------------------------------------------------
    // Stream Event Operations
    // ------------------------------------------------
    Task<int> GetNextStreamSequence(Guid runId, string? conversationId);
    Task AppendStreamEvents(List<StreamEvent> events);
    Task UpdateStreamEventsHideFromReply(List<Guid> streamEventIds, bool hideFromReply);
    Task<List<StreamEvent>> GetRunStreamEvents(Guid runId);
    Task<List<StreamEvent>> GetConversationStreamEvents(string conversationId);
    Task<List<StreamEvent>> GetConversationStreamEventTail(string conversationId, int? beforeSequenceNumber, int take);
    Task<List<StreamEvent>> GetConversationStreamEventsByMessageIds(string conversationId, List<string> messageIds);
    Task<List<StreamEvent>> GetConversationStreamEventsByToolCallIds(string conversationId, List<string> toolCallIds);
    Task<List<StreamEvent>> GetConversationStateStreamEvents(string conversationId);

    // ------------------------------------------------
    // Model Call Metric Operations
    // ------------------------------------------------
    Task AppendModelCallMetric(ModelCallMetric metric);
    Task<ModelCallUsageSummary> GetConversationModelCallUsage(string conversationId);
    Task<ModelCallMetricsDashboard> GetModelCallMetricsDashboard(ModelCallMetricsDashboardRequest request);
    Task AppendWorkflowRunMetric(WorkflowRunMetric metric);
    Task<WorkflowRunMetricsDashboard> GetWorkflowRunMetricsDashboard(WorkflowRunMetricsDashboardRequest request);

    // ------------------------------------------------
    // ConnectorConfig Operations
    // ------------------------------------------------
    Task<List<ConnectorConfig>> GetConnectorConfigs();
    Task<ConnectorConfig?> GetConnectorConfig(string configId);
    Task UpsertConnectorConfig(ConnectorConfig config);
    Task UpsertConnectorConfigs(IReadOnlyCollection<ConnectorConfig> configs);

    // ------------------------------------------------
    // Connector Operations
    // ------------------------------------------------
    Task<List<ConnectorSummary>> GetConnectorSummaries();
    Task<int> GetConnectorSummaryCount(string? search);
    Task<List<ConnectorSummary>> GetConnectorSummaries(string? search, ConnectorSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task<Connector> GetConnector(Guid connectionId, bool hideSecrets = true);
    Task UpsertConnector(Connector connection, bool hideSecrets = true);
    Task DeleteConnector(Guid connectionId);

    // ------------------------------------------------
    // ModelConfig Operations
    // ------------------------------------------------
    Task<List<ModelConfig>> GetModelConfigs();
    Task<ModelConfig?> GetModelConfig(string configId);
    Task UpsertModelConfig(ModelConfig config);
    Task UpsertModelConfigs(IReadOnlyCollection<ModelConfig> configs);

    // ------------------------------------------------
    // Model Operations
    // ------------------------------------------------
    Task<List<ModelSummary>> GetModelSummaries();
    Task<int> GetModelSummaryCount(string? search);
    Task<List<ModelSummary>> GetModelSummaries(string? search, ModelSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task<Model> GetModel(Guid modelId, bool hideSecrets = true);
    Task UpsertModel(Model model);
    Task DeleteModel(Guid modelId);

    // ------------------------------------------------
    // EvalConfig Operations
    // ------------------------------------------------
    Task<int> GetEvalConfigSummaryCount(string? search);
    Task<List<EvalConfigSummary>> GetEvalConfigSummaries(string? search, EvalConfigSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task<EvalConfig> GetEvalConfig(Guid evalConfigId);
    Task<EvalConfigDetail> GetEvalConfigDetail(Guid evalConfigId);
    Task<TransferEvaluationPackage> GetEvalTransferPackage(Guid evalConfigId);
    Task<int> GetEvalRunSummaryCount(Guid evalConfigId, string? search);
    Task<List<EvalRunSummary>> GetEvalRunSummaries(Guid evalConfigId, string? search, EvalRunSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task UpsertEvalRunGraderSummaries(List<EvalRunGraderSummary> graderSummaries);
    Task<EvalRun> GetEvalRun(Guid evalRunId);
    Task<EvalRunDetail> GetEvalRunDetail(Guid evalRunId);
    Task<List<EvalRunRowDetail>> GetEvalRunRows(Guid evalRunId, string? search, EvalRunRowSortField sortBy, SortDirection sortDirection, int skip, int take);
    Task<int> GetEvalRunRowCount(Guid evalRunId, string? search);
    Task<List<EvalRunRowGrader>> GetEvalRunRowGraders(Guid evalRunId, Guid evalGraderId);
    Task UpsertEvalConfig(EvalConfig evalConfig);
    Task DeleteEvalConfig(Guid evalConfigId);
    Task UpsertEvalGraders(List<EvalGrader> graders);
    Task DeleteEvalGrader(Guid evalGraderId);
    Task UpsertEvalColumns(List<EvalColumn> columns);
    Task DeleteEvalColumn(Guid evalColumnId);
    Task UpsertEvalRows(List<EvalRow> rows);
    Task InsertEvalRowsWithData(List<EvalRow> rows, List<EvalData> data);
    Task DeleteEvalRow(Guid evalRowId);
    Task UpsertEvalData(List<EvalData> data);
    Task DeleteEvalData(Guid evalDataId);
    Task RequestCancelEvalRun(Guid evalRunId);
    Task RenameEvalRun(Guid evalRunId, string name);
    Task MoveEvalRun(Guid evalRunId, MoveDirection direction);
    Task DeleteEvalRun(Guid evalRunId);
    Task<bool> UpsertEvalRun(EvalRun evalRun, bool allowInsert = true);
    Task<bool> UpsertEvalRunRows(List<EvalRunRow> runRows, bool allowInsert = true);
    Task<bool> UpsertEvalRunRowGraders(List<EvalRunRowGrader> runRowGraders, bool allowInsert = true);

    // ------------------------------------------------
    // Setting Operations
    // ------------------------------------------------
    Task<List<Setting>> GetSettings();
    Task<Setting?> GetSetting(string name);
    Task UpsertSetting(Setting model);

    // ------------------------------------------------
    // Asset Operations
    // ------------------------------------------------
    Task<Asset> GetAsset(Guid assetId);
    Task<int> GetAssetCount(AssetScope scope, string? search, Guid? runId = null, string? conversationId = null, Guid? folderId = null, bool topLevelOnly = false);
    Task<List<Asset>> GetAssetsByScope(
        AssetScope scope,
        string? search,
        AssetSortField sortBy,
        SortDirection sortDirection,
        int skip,
        int take,
        Guid? runId = null,
        string? conversationId = null,
        Guid? folderId = null,
        bool topLevelOnly = false
    );
    Task<List<Asset>> GetRunAssets(Guid runId);
    Task<Asset?> GetRunAssetByName(Guid runId, string name);
    Task<Asset?> GetConversationAssetByName(string conversationId, string name);
    Task<Asset?> GetLibraryAssetByFolderAndName(string folderName, string name);
    Task<Asset?> GetLibraryAssetByLocationAndName(Guid? folderId, string name);
    Task<Asset?> GetLibraryAssetByName(string name);
    Task UpsertAsset(Asset asset);
    Task DeleteAsset(Guid assetId);

    Task<AssetFolder> GetAssetFolder(Guid folderId);
    Task<AssetFolder?> GetAssetFolderByName(string name);
    Task<int> GetAssetFolderCount(string? search);
    Task<List<AssetFolder>> GetAssetFolders(string? search, SortDirection sortDirection, int skip, int take);
    Task<int> GetAssetFolderAssetCount(Guid folderId);
    Task UpsertAssetFolder(AssetFolder folder);
    Task DeleteAssetFolder(Guid folderId);
}
