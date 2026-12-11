namespace SharpOMatic.Engine.Services;

public class NodeExecutionService(INodeQueueService queue, IRunNodeFactory runNodeFactory) : INodeExecutionService
{
    public const int DEFAULT_RUN_HISTORY_LIMIT = 50;
    public const int DEFAULT_NODE_RUN_LIMIT = 500;
    public const int DEFAULT_TRACE_RETENTION_DAYS = 14;
    public const string TRACE_RETENTION_DAYS_SETTING = "TraceRetentionDays";
    private const string DEFAULT_BATCH_OUTPUT_PATH = "output";
    private const int TRACE_PRUNE_BATCH_SIZE = 100;
    private static readonly TimeSpan TRACE_PRUNE_TIME_LIMIT = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _pruneTraceHistoryLock = new(1, 1);
    private readonly SemaphoreSlim _semaphore = new(50);

    public async Task RunQueueAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await _semaphore.WaitAsync(cancellationToken);

            try
            {
                var nextNode = await queue.DequeueAsync(cancellationToken);

                _ = Task.Run(
                    async () =>
                    {
                        try
                        {
                            // If the workflow has already been failed, then ignore the node execution
                            if (nextNode.ThreadContext.ProcessContext.Run.RunStatus != RunStatus.Failed)
                                await ProcessNode(nextNode);
                        }
                        finally
                        {
                            _semaphore.Release();
                        }
                    },
                    cancellationToken
                );
            }
            catch (OperationCanceledException)
            {
                _semaphore.Release();

                // Graceful shutdown
                break;
            }
            catch
            {
                _semaphore.Release();
                throw;
            }
        }
    }

    private async Task ProcessNode(NextNodeData nextNode)
    {
        var threadContext = nextNode.ThreadContext;
        var node = nextNode.Node;
        var processContext = threadContext.ProcessContext;

        try
        {
            threadContext.NodeId = node.Id;

            if (threadContext.CurrentContext is BatchContext batchContext && batchContext.ContinueNodeId == node.Id)
            {
                if (batchContext.Parent is null)
                    throw new SharpOMaticException("Batch context is missing a parent execution context.");

                threadContext.CurrentContext = batchContext.Parent;
                processContext.UntrackContext(batchContext);
            }

            if (processContext.Run.RunStatus == RunStatus.Failed)
                return;

            if (!processContext.TryIncrementNodesRun(out _))
                throw new SharpOMaticException($"Hit run node limit of {processContext.RunNodeLimit}");

            var nodeResult = await RunNode(nextNode);
            if (processContext.Run.RunStatus == RunStatus.Failed)
                return;

            if (nodeResult.Outcome == NodeExecutionOutcome.Suspend)
            {
                processContext.RequestConversationSuspend(threadContext, node, nodeResult);
                processContext.RemoveThread(threadContext);

                if (processContext.UpdateThreadCount(-1) == 0)
                    await RunCompleted(threadContext, RunStatus.Suspended, nodeResult.Message);

                return;
            }

            List<NextNodeData> nextNodes = nodeResult.NextNodes;
            if (nextNodes.Count == 0 && TryHandleBatchCompletion(threadContext, out var batchNextNodes))
                nextNodes = batchNextNodes;

            var continues = nextNodes.Any(nextNode => ReferenceEquals(nextNode.ThreadContext, threadContext));
            if (!continues)
            {
                var gosubContext = GosubContext.Find(threadContext.CurrentContext);
                if (gosubContext is not null && gosubContext.DecrementThreads() == 0)
                {
                    if (gosubContext.Parent is null)
                        throw new SharpOMaticException("Gosub context is missing a parent execution context.");

                    gosubContext.MergeOutput(processContext, threadContext.NodeContext);
                    threadContext.NodeContext = gosubContext.ParentContext;
                    threadContext.CurrentContext = gosubContext.Parent;

                    var returnNode = gosubContext.ReturnNode;

                    processContext.UntrackContext(gosubContext);
                    if (gosubContext.ChildWorkflowContext is not null)
                        processContext.UntrackContext(gosubContext.ChildWorkflowContext);

                    if (returnNode is not null)
                    {
                        nextNodes = [new NextNodeData(threadContext, returnNode)];
                        continues = true;
                    }
                }

                if (!continues)
                {
                    if (!threadContext.Retired)
                        processContext.RecordCompletionContext(threadContext.NodeContext);

                    processContext.RemoveThread(threadContext);
                }
            }

            if (processContext.UpdateThreadCount(nextNodes.Count - 1) == 0)
            {
                if (processContext.Run.RunStatus == RunStatus.Failed)
                    return;

                await RunCompleted(threadContext, RunStatus.Success, "Success");
            }
            else
            {
                foreach (var queuedNode in nextNodes)
                    queue.Enqueue(queuedNode);
            }
        }
        catch (Exception ex)
        {
            await RunCompleted(threadContext, RunStatus.Failed, "Failed", ex.Message, ex, node);
        }
    }

    private async Task RunCompleted(ThreadContext threadContext, RunStatus runStatus, string message, string? error = "", Exception? exception = null, NodeEntity? failedNode = null)
    {
        var processContext = threadContext.ProcessContext;

        processContext.Run.RunStatus = runStatus;
        processContext.Run.Message = message;
        processContext.Run.Error = error;
        processContext.Run.Stopped = DateTime.Now;

        // If no EndNode was encountered then use the output of the last run node. A retired thread
        // (fan-in early arrival, in-flight batch slice) may perform the final decrement after the real
        // last chain has finished, so its stale context must not win over the recorded completion context.
        if (processContext.Run.OutputContext is null)
        {
            var completionContext = threadContext.Retired ? processContext.CompletionContext ?? threadContext.NodeContext : threadContext.NodeContext;

            try
            {
                processContext.Run.OutputContext = ContextSerializationHelper.SerializeForPersistence(completionContext, processContext.JsonConverters);
            }
            catch (SharpOMaticException ex)
            {
                processContext.Run.RunStatus = RunStatus.Failed;
                processContext.Run.Message = "Failed";
                processContext.Run.Error = ex.Message;
                processContext.Run.OutputContext = null;
                runStatus = RunStatus.Failed;
                error = ex.Message;
                exception = ex;
                failedNode ??= ResolveFailedNode(threadContext);
            }
        }

        var (runMetric, runReference) = await AppendWorkflowRunMetric(processContext, threadContext, exception, failedNode);
        if (runMetric is not null)
        {
            processContext.Run.ModelCallCount = runMetric.ModelCallCount;
            processContext.Run.TotalModelCost = runMetric.TotalModelCost;
        }

        await UpdateConversationState(processContext, runStatus, error);
        await processContext.RunUpdated();

        processContext.CompletionSource?.TrySetResult(processContext.Run);

        SharpOMaticDiagnostics.CompleteRunActivity(processContext.RunActivity, processContext.Run, runMetric, runReference);

        await PruneExecutionHistory(processContext);
        await PruneTraceHistory(processContext.RepositoryService);

        var notifications = processContext.ServiceScope.ServiceProvider.GetServices<IEngineNotification>();
        foreach (var notification in notifications)
        {
            // Notify in separate task in case called instance performs a long running action
            _ = Task.Run(async () =>
            {
                await notification.RunCompleted(
                    processContext.Run.RunId,
                    processContext.Run.WorkflowId,
                    processContext.Run.ConversationId,
                    processContext.Run.RunStatus,
                    processContext.Run.OutputContext,
                    processContext.Run.Error
                );
            });
        }

        processContext.ServiceScope.Dispose();
    }

    private static async Task<(WorkflowRunMetric? Metric, (string? ReferenceId, string? ReferenceType) Reference)> AppendWorkflowRunMetric(
        ProcessContext processContext,
        ThreadContext threadContext,
        Exception? exception,
        NodeEntity? failedNode
    )
    {
        try
        {
            var run = processContext.Run;
            var workflow = await processContext.RepositoryService.GetWorkflow(run.WorkflowId);
            if (run.RunStatus == RunStatus.Failed)
                failedNode ??= ResolveFailedNode(threadContext);
            else
                failedNode = null;
            var started = run.Started ?? run.Created;
            var finished = run.Stopped ?? DateTime.Now;
            var attribution = MetricAttributionHelper.Resolve(workflow, threadContext.NodeContext);
            var reference = MetricAttributionHelper.ResolveReference(workflow, threadContext.NodeContext);

            var metric = new WorkflowRunMetric()
            {
                Id = Guid.NewGuid(),
                Created = DateTime.UtcNow,
                Started = started,
                Finished = finished,
                Duration = Math.Max(0, (long)(finished - started).TotalMilliseconds),
                RunId = run.RunId,
                WorkflowId = run.WorkflowId,
                WorkflowName = workflow.Name,
                WorkflowVersion = workflow.Version,
                Succeeded = run.RunStatus == RunStatus.Success,
                RunStatus = run.RunStatus,
                ErrorType = exception?.GetBaseException().GetType().FullName,
                ErrorMessage = string.IsNullOrWhiteSpace(run.Error) ? null : run.Error,
                FailedNodeEntityId = failedNode?.Id,
                FailedNodeTitle = failedNode?.Title,
                FailedNodeType = failedNode?.NodeType,
                ConversationId = run.ConversationId,
                TurnNumber = run.TurnNumber,
                IsConversationRun = !string.IsNullOrWhiteSpace(run.ConversationId),
                TenantId = attribution.TenantId,
                UserId = attribution.UserId,
            };

            await processContext.RepositoryService.AppendWorkflowRunMetric(metric);
            return (metric, reference);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to append workflow run metric for run '{processContext.Run.RunId}': {ex.Message}");
            return (null, default);
        }
    }

    private static NodeEntity? ResolveFailedNode(ThreadContext threadContext)
    {
        if (threadContext.NodeId == Guid.Empty)
            return null;

        return threadContext.WorkflowContext.Workflow.Nodes.FirstOrDefault(node => node.Id == threadContext.NodeId);
    }

    private Task<NodeExecutionResult> RunNode(NextNodeData nextNode)
    {
        var runner = runNodeFactory.Create(nextNode.ThreadContext, nextNode.Node);
        return runner.Execute(new NodeExecutionRequest() { InvocationKind = nextNode.InvocationKind, ResumeInput = nextNode.ResumeInput });
    }

    private async Task UpdateConversationState(ProcessContext processContext, RunStatus runStatus, string? error)
    {
        if (processContext.Conversation is null)
            return;

        var conversation = processContext.Conversation;
        var modelCallUsage = await processContext.RepositoryService.GetConversationModelCallUsage(conversation.ConversationId);
        conversation.Updated = DateTime.UtcNow;
        conversation.LastRunId = processContext.Run.RunId;
        conversation.ModelCallCount = modelCallUsage.ModelCallCount;
        conversation.TotalModelCost = modelCallUsage.TotalModelCost;

        if (runStatus == RunStatus.Suspended)
        {
            var pending = processContext.PendingConversationSuspend ?? throw new SharpOMaticException("Suspended run is missing a conversation checkpoint.");
            conversation.Status = ConversationStatus.Suspended;
            conversation.LastError = null;
            await processContext.RepositoryService.UpsertConversationCheckpoint(
                new ConversationCheckpoint()
                {
                    ConversationId = conversation.ConversationId,
                    ResumeMode = ConversationResumeMode.ResumeNode,
                    ResumeNodeId = pending.ResumeNodeId,
                    ContextJson = pending.ContextJson,
                    ResumeStateJson = pending.ResumeStateJson,
                    WorkflowSnapshotsJson = pending.WorkflowSnapshotsJson,
                    GosubStackJson = pending.GosubStackJson,
                    CheckpointCreated = DateTime.UtcNow,
                    SourceRunId = processContext.Run.RunId,
                }
            );
        }
        else if (runStatus == RunStatus.Success)
        {
            conversation.Status = ConversationStatus.Completed;
            conversation.LastError = null;
            await processContext.RepositoryService.UpsertConversationCheckpoint(
                new ConversationCheckpoint()
                {
                    ConversationId = conversation.ConversationId,
                    ResumeMode = ConversationResumeMode.StartNode,
                    ResumeNodeId = null,
                    ContextJson = processContext.Run.OutputContext,
                    ResumeStateJson = null,
                    WorkflowSnapshotsJson = null,
                    GosubStackJson = null,
                    CheckpointCreated = DateTime.UtcNow,
                    SourceRunId = processContext.Run.RunId,
                }
            );
        }
        else if (runStatus == RunStatus.Failed)
        {
            if (processContext.Checkpoint is null)
                conversation.Status = ConversationStatus.Created;
            else
                conversation.Status = processContext.Checkpoint.ResumeMode == ConversationResumeMode.StartNode ? ConversationStatus.Completed : ConversationStatus.Suspended;

            conversation.LastError = error;
        }

        await processContext.RepositoryService.UpsertConversation(conversation);
    }

    private bool TryHandleBatchCompletion(ThreadContext threadContext, out List<NextNodeData> nextNodes)
    {
        nextNodes = [];

        if (threadContext.CurrentContext is not BatchContext batchContext)
            return false;

        if (batchContext.ProcessNode is null || batchContext.BaseContextJson is null)
            return false;

        lock (batchContext)
        {
            if (threadContext.BatchIndex is null)
                throw new SharpOMaticException("Batch thread is missing a batch index.");

            if (!string.IsNullOrWhiteSpace(batchContext.OutputArrayPath))
            {
                if (threadContext.NodeContext.TryGet<object?>(batchContext.OutputArrayPath, out var batchOutputValue))
                    batchContext.BatchOutputs[threadContext.BatchIndex.Value] = batchOutputValue;
            }

            batchContext.CompletedBatches++;
            batchContext.InFlightBatches--;

            if (batchContext.NextItemIndex < batchContext.BatchItems.Count)
            {
                var batchSlice = CreateBatchSlice(batchContext.BatchItems, batchContext.NextItemIndex, batchContext.BatchSize);
                if (batchSlice.Count > 0)
                {
                    var batchIndex = batchContext.NextBatchIndex++;
                    batchContext.NextItemIndex += batchSlice.Count;
                    batchContext.InFlightBatches++;

                    threadContext.NodeContext = CreateBatchContextObject(batchContext, batchSlice, threadContext.ProcessContext.JsonConverters);
                    threadContext.BatchIndex = batchIndex;
                    nextNodes = [new NextNodeData(threadContext, batchContext.ProcessNode)];
                    return true;
                }
            }

            if (batchContext.InFlightBatches == 0)
            {
                var mergedContext = ContextObject.Deserialize(batchContext.BaseContextJson, threadContext.ProcessContext.JsonConverters);

                if (!string.IsNullOrWhiteSpace(batchContext.OutputArrayPath))
                {
                    for (var index = 0; index < batchContext.NextBatchIndex; index++)
                    {
                        if (batchContext.BatchOutputs.TryGetValue(index, out var outputValue))
                            threadContext.ProcessContext.MergeOutputValue(mergedContext, batchContext.OutputArrayPath, outputValue);
                    }
                }

                batchContext.MergedContext = mergedContext;
                threadContext.NodeContext = mergedContext;
                threadContext.BatchIndex = null;

                if (batchContext.ContinueNode is null)
                    return true;

                nextNodes = [new NextNodeData(threadContext, batchContext.ContinueNode)];
                return true;
            }
        }

        // Other batch slices are still in flight; retire this thread so its slice context cannot
        // become the run output if it performs the final thread-count decrement late.
        threadContext.Retired = true;
        threadContext.BatchIndex = null;
        return true;
    }

    private static ContextObject CreateBatchContextObject(BatchContext batchContext, ContextList slice, IEnumerable<JsonConverter> jsonConverters)
    {
        var context = ContextObject.Deserialize(batchContext.BaseContextJson, jsonConverters);
        if (!context.TrySet(batchContext.InputArrayPath, slice))
            throw new SharpOMaticException($"Batch node cannot set '{batchContext.InputArrayPath}' into context.");

        return context;
    }

    private static ContextList CreateBatchSlice(ContextList items, int startIndex, int batchSize)
    {
        var slice = new ContextList();
        var endIndex = Math.Min(items.Count, startIndex + batchSize);
        for (var index = startIndex; index < endIndex; index++)
            slice.Add(items[index]);

        return slice;
    }

    // Traces and informations are debugging aids, so they are removed once older than the retention setting, and the run's
    // own input and output context snapshots are cleared at the same age. A value of zero or less keeps everything indefinitely.
    internal async Task PruneTraceHistory(IRepositoryService repository)
    {
        // Runs often finish together. One pruner at a time is enough, as a second one would only contend over the same rows.
        if (!await _pruneTraceHistoryLock.WaitAsync(0))
            return;

        try
        {
            var retentionDaysSetting = await repository.GetSetting(TRACE_RETENTION_DAYS_SETTING);
            var retentionDays = retentionDaysSetting?.ValueInteger ?? DEFAULT_TRACE_RETENTION_DAYS;

            // Nothing can be older than a retention longer than the supported date range
            if (retentionDays <= 0 || retentionDays >= (DateTime.Now - DateTime.MinValue).TotalDays)
                return;

            // Records are stamped with local time, so the cutoff must be local time as well.
            // A backlog too large for one time limit is left for the next run to continue.
            await repository.PruneRunDiagnostics(DateTime.Now.AddDays(-retentionDays), TRACE_PRUNE_BATCH_SIZE, TRACE_PRUNE_TIME_LIMIT);
        }
        catch
        {
            // A failed prune is retried at the end of the next run, and batches already removed stay removed
        }
        finally
        {
            _pruneTraceHistoryLock.Release();
        }
    }

    private async Task PruneExecutionHistory(ProcessContext processContext)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(processContext.Run.ConversationId))
            {
                var conversationHistoryLimitSetting = await processContext.RepositoryService.GetSetting("ConversationHistoryLimit");
                var conversationHistoryLimit = conversationHistoryLimitSetting?.ValueInteger ?? DEFAULT_RUN_HISTORY_LIMIT;
                if (conversationHistoryLimit < 0)
                    conversationHistoryLimit = 0;

                await processContext.RepositoryService.PruneWorkflowConversations(processContext.Run.WorkflowId, conversationHistoryLimit);
            }
            else
            {
                var runHistoryLimitSetting = await processContext.RepositoryService.GetSetting("RunHistoryLimit");

                var runHistoryLimit = runHistoryLimitSetting?.ValueInteger ?? DEFAULT_RUN_HISTORY_LIMIT;
                if (runHistoryLimit < 0)
                    runHistoryLimit = 0;

                await processContext.RepositoryService.PruneWorkflowRuns(processContext.Run.WorkflowId, runHistoryLimit);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to prune execution history for workflow '{processContext.Run.WorkflowId}': {ex.Message}");
        }
    }
}
