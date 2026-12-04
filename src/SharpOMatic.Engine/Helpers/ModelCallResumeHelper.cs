namespace SharpOMatic.Engine.Helpers;

/// <summary>
/// Prepares the conversation a model call has completed so far so that another model can carry on from it.
/// </summary>
public static class ModelCallResumeHelper
{
    /// <summary>
    /// Returns the completed part of a conversation, in a form any provider can continue from. Reasoning is
    /// removed because it is private to the model that produced it and often encrypted for that provider, and
    /// error and usage content is removed because it is not part of the conversation. Only whole tool rounds
    /// are kept: a tool call without its result, or a result without its call, is rejected by every provider.
    /// </summary>
    public static List<ChatMessage> BuildResumeMessages(IEnumerable<ChatMessage> completed)
    {
        ArgumentNullException.ThrowIfNull(completed);

        var cleaned = new List<ChatMessage>();
        foreach (var message in completed)
        {
            var contents = message.Contents.Where(content => content is not (TextReasoningContent or ErrorContent or UsageContent)).ToList();
            if (contents.Count == 0)
                continue;

            var copy = message.Clone();
            copy.Contents = contents;
            cleaned.Add(copy);
        }

        return KeepCompleteToolRounds(cleaned);
    }

    private static List<ChatMessage> KeepCompleteToolRounds(List<ChatMessage> messages)
    {
        var kept = new List<ChatMessage>(messages.Count);
        var index = 0;

        while (index < messages.Count)
        {
            var message = messages[index];
            var calls = message.Contents.OfType<FunctionCallContent>().ToList();

            if (calls.Count == 0)
            {
                // A result with no call before it is an orphan, so it is dropped rather than sent.
                if (!message.Contents.OfType<FunctionResultContent>().Any())
                    kept.Add(message);

                index += 1;
                continue;
            }

            var roundEnd = index + 1;
            var results = new List<FunctionResultContent>();
            while (roundEnd < messages.Count && messages[roundEnd].Contents.OfType<FunctionResultContent>().Any())
            {
                results.AddRange(messages[roundEnd].Contents.OfType<FunctionResultContent>());
                roundEnd += 1;
            }

            // The first round with a missing result ends the conversation: everything after it depends on it.
            if (!AllCallsAnswered(calls, results))
                break;

            for (var copyIndex = index; copyIndex < roundEnd; copyIndex += 1)
                kept.Add(messages[copyIndex]);

            index = roundEnd;
        }

        return kept;
    }

    private static bool AllCallsAnswered(List<FunctionCallContent> calls, List<FunctionResultContent> results)
    {
        if (results.Count < calls.Count)
            return false;

        // Providers that give calls no id can only be matched by count.
        if (calls.Any(call => string.IsNullOrWhiteSpace(call.CallId)))
            return true;

        var answered = new HashSet<string>(results.Select(result => result.CallId).OfType<string>(), StringComparer.Ordinal);
        return calls.All(call => answered.Contains(call.CallId));
    }
}
