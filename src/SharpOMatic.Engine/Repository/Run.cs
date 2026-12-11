namespace SharpOMatic.Engine.Repository;

[Index(nameof(WorkflowId), nameof(Created))]
[Index(nameof(WorkflowId), nameof(RunStatus))]
[Index(nameof(Created))]
public class Run
{
    [Key]
    public required Guid RunId { get; set; }
    public required Guid WorkflowId { get; set; }

    [MaxLength(256)]
    public string? ConversationId { get; set; }
    public int? TurnNumber { get; set; }
    public required DateTime Created { get; set; }
    public required RunStatus RunStatus { get; set; }
    public bool NeedsEditorEvents { get; set; }
    public DateTime? Started { get; set; }
    public DateTime? Stopped { get; set; }
    public string? InputEntries { get; set; }
    public string? InputContext { get; set; }
    public string? OutputContext { get; set; }
    public string? CustomData { get; set; }
    public string? Message { get; set; }
    public string? Error { get; set; }
    public int ModelCallCount { get; set; }
    public decimal TotalModelCost { get; set; }
}
