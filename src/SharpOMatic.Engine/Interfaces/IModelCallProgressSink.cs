namespace SharpOMatic.Engine.Interfaces;

public interface IModelCallProgressSink
{
    Task OnTextStartAsync(string messageId);
    Task OnTextDeltaAsync(string messageId, string textDelta);
    Task OnTextEndAsync(string messageId);
    Task OnReasoningAsync(string reasoningId, string text);
    Task OnToolCallAsync(string toolCallId, string? toolName, string? argsSnapshot = null, string? parentMessageId = null, string? data = null);
    Task OnToolCallResultAsync(string messageId, string toolCallId, string content);
    Task OnToolInvocationStartedAsync(string? toolName) => Task.CompletedTask;

    /// <summary>
    /// The conversation that earlier attempts of this call completed, which the next attempt must continue from
    /// instead of starting again. Empty on the first attempt, and for sinks that do not support resuming.
    /// </summary>
    IReadOnlyList<ChatMessage> ResumeMessages => [];

    /// <summary>
    /// Called by a caller that failed after completing tool rounds, with the messages it completed in this
    /// attempt and the usage they cost. Without it, a call that has run tools cannot continue on another model.
    /// </summary>
    void RecordResumeCheckpoint(IReadOnlyList<ChatMessage> completedMessages, UsageDetails? usage) { }
    Task CompleteAsync();
    Task PersistAsync();
}
