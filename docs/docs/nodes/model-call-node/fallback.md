---
title: Fallback Models
sidebar_position: 2
---

A **ModelCall** can contain an ordered list of model instances. The first model is the primary model. If an eligible call to that model fails, SharpOMatic can try the next configured model.

Use **Add Fallback** in the primary model card's header on the node's **Details** tab to add another model. Fallback models can use another model on the same provider or a completely different connector and provider. Using an independent provider or connector generally provides better protection from a provider-wide outage. Deleting a fallback from its card header requires confirmation.

The primary model and first fallback are shown in matching cards on the same row when space permits. Additional fallbacks continue in order, and the cards stack automatically on narrower screens.

Each fallback card shows the same available information fields as the primary card, using the fallback model's values.

Each model has its own call parameter values. This is important because providers can expose different reasoning controls, token limits, sampling settings, and structured-output options. Prompt, instructions, context paths, output paths, and AG-UI behavior remain shared by the node.

Use **Disable** in a model card header to temporarily skip that model without changing the configured order. A disabled primary is not called, so the first enabled fallback becomes attempt 1. Compatibility warnings remain relative to the configured primary because they describe the intended behavior when it is enabled again. Disabled cards remain visible and can be restored with **Enable**. If every model is disabled, the node fails with `No enabled models are configured`.

## Compatibility

The editor displays warnings when a fallback differs from the primary. The engine also validates required capabilities before starting the call.

A fallback must support the features actively used by the node, including:

- text input
- image input when an image input path is configured
- tool calling when tools are selected
- structured output when the output mode is not plain text

The editor also checks the active settings from the primary model's **Tool Calling** and **Structured Output** tabs. It warns when a fallback does not support tool calling for the selected tools, the selected structured-output type, or a selected capability value allowed by the primary metadata but not by the fallback metadata.

At execution time, SharpOMatic copies the primary Tool Calling and Structured Output values into a fallback when that fallback's metadata declares the same field and accepts the selected type, enum value, or numeric range. Selected tool names and structured-output schema details are also shared when their associated capability and mode are compatible. An incompatible value is not copied; the fallback retains its own configured value and the editor warning remains visible.

Differences such as a smaller context window, a different output-token limit, or provider-specific reasoning controls may require separate fallback parameter values.

## When fallback is used

Each model is tried once by default, so a failed model moves straight to the next configured model. If you raise `MaxTries`, the failed model is [retried](./retries.md) first and fallback happens only once its tries are exhausted.

By default **any** failure falls back to the next model, whatever the cause:

- provider rate limiting, including HTTP 429
- provider HTTP 5xx responses
- network failures
- timeouts, including a call that exceeds its [timeout](./timeout.md)
- invalid requests, missing credentials, and configuration errors on that model

Only cancellation does not use fallback by default. When the last model fails, its error is the error of the node.

Fallback is deliberately conservative about output. SharpOMatic does not try another model for a request that has already produced assistant, reasoning, or tool-call output, because the visible output would be duplicated. A request that produced nothing can be made again. Before any tool has run, the next model starts from the original input. After tool rounds have completed, the next model continues the conversation from where it stopped, as described below.

## Continuing after tool calls

A model call with tools is a loop of requests. When a request in that loop fails before returning anything, which is typically a rate limit or capacity error, earlier rounds have already run their tools. Starting again would run those tools again, so SharpOMatic does not. The next model, or the same model when [retries](./retries.md) are enabled, is given the conversation completed so far and carries on from there:

- The carried conversation is the original input plus every complete tool call and its result.
- Reasoning is removed from it. Reasoning is private to the model that produced it and is often encrypted for one provider, so removing it lets the conversation move to another model, provider, or region.
- Only whole tool rounds are carried. A tool call without its result is dropped, along with anything after it.
- Tools are not run again, the user prompt is not streamed again, and everything already streamed or recorded stays as it is.
- Each failed attempt writes its own metric row, including the tokens used by the requests it completed. The model that finishes the call reports only its own usage.

This applies to calls that stream, which is the default. A node that uses batch output, or that suppresses all AG-UI output, makes a single non-streaming request whose completed rounds cannot be recovered. If such a call has run tools it is not continued, and it fails with its original error. A tool that throws is first reported to the model as an error result, which is the default behavior of the function-invoking chat client. If the tool keeps failing, the call fails and is not continued on another model, because the request that asked for the tool had produced output.

A provider can still reject a conversation written by another model, for example one that expects its own tool-call signatures or thinking blocks. Test each fallback model with a call that uses tools before relying on it.

Hosts can customize the safe fallback decision with [`IEngineNotification.ModelFallbackOverride`](../../programmatic/run-workflow.md#model-fallback-override). Hard safety restrictions cannot be overridden.

Provider-specific callers can also translate custom SDK exceptions through `IModelCaller.ModelFallbackFailureOverride`. Returning null delegates to SharpOMatic's standard HTTP, timeout, network, cancellation, and configuration classifier.

The built-in OpenAI caller translates `ClientResultException` and Azure `RequestFailedException`; Anthropic translates its API, workload-identity, and I/O exceptions; and Google translates `ClientError`, `ServerError`, and WebSocket failures. This preserves provider status codes such as 401, 429, 500, 503, and Anthropic's overloaded 529 response in fallback metrics and policy decisions.

## Existing workflows

Version 1 workflows are upgraded in memory when loaded. Their existing `ModelId` and call parameters become the first entry in the ordered model list. Merely loading a workflow does not write to the database; the version 2 representation is persisted on the next normal save.
