---
title: Timeout
sidebar_position: 3
---

Every provider call made by a **ModelCall** node is limited by a timeout. When a call runs longer than that, it is abandoned and counts as a failed try, so the node moves on to a [retry](./retries.md) or the next [fallback model](./fallback.md) instead of waiting indefinitely.

The timeout is measured in **seconds**. It defaults to **600 seconds (10 minutes)** for every model call in the engine, and a node can override it.

## Engine-wide default

The **Model Timeout (s)** setting on the **Settings** page is the default for every model call. It is stored in the database, takes effect on the next model call without a restart, and starts at 600 seconds when the engine first creates it. The value must be greater than zero; a call fails with a clear error if it is not. If the value is cleared, the default of 600 seconds is used.

## Per node

On the **Details** tab, **Timeout (seconds)** overrides the **Settings** value for that node. Leave it blank to use the setting. Workflows saved before this property existed have no value and use the setting.

The node's timeout applies to every model in the node, including its fallback models, and to every try of each model. It is the time allowed for one provider call, not for the whole node: with retries enabled, a node can run for up to `MaxTries` times the timeout per model.

## What the timeout covers

SharpOMatic passes the timeout to the provider SDK when it builds the client, and turns off that SDK's own retries so a slow call is never repeated underneath the engine.

| Provider | SDK setting used |
| --- | --- |
| OpenAI and Azure OpenAI | `NetworkTimeout` on the client options, with the SDK retry policy set to no retries |
| Anthropic and Foundry Anthropic | `Timeout` on the client, with `MaxRetries` set to 0 |
| Google | `HttpOptions.Timeout` in milliseconds, with no `RetryOptions` so the SDK makes a single attempt |

A call that exceeds the timeout fails with a failure category of **Timeout**. Earlier versions recorded these as **Cancellation**, so older metrics rows may show timeouts under that category.

## Host-supplied clients

If your host supplies its own provider client through an [`IEngineNotification` override](../../programmatic/run-workflow.md), the engine cannot configure that client. Override the overload that also receives a `ModelClientSettings` and apply `settings.Timeout` yourself, and turn off the SDK's own retries so the engine remains the only retry layer.
