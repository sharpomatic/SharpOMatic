---
title: Repository
sidebar_position: 6
---

The repository is the persistent store for workflows and other data.
To provide flexibility in storage options, it uses Entity Framework Core.
Assets are not stored here; they use a separate storage mechanism, while asset metadata is stored in the repository.

## Storage
The major types of data stored are:

- **Workflows**: store workflow metadata plus JSON blobs for nodes and connections.
- **Runs**: store run status, timestamps, and serialized input/output context.
- **Traces**: store per-node execution status, messages, and context snapshots.
- **Informations**: store node-level information messages and structured data published during runs.
- **Conversations**: store conversation status, checkpoints, turn numbers, last run references, and errors.
- **Events**: store text, reasoning, tool-call, activity, state, step, and custom events emitted during runs and conversations.
- **Evals**: store evaluation definitions, columns, rows, row data, graders, runs, run rows, grader results, and grader summaries.
- **Metadata**: store predefined metadata for known connectors and models.
- **Connectors**: store user-defined connector instances.
- **Models**: store user-defined model instances.
- **Assets**: store asset metadata, scopes, run/conversation links, media types, sizes, and storage keys.
- **Asset folders**: store reusable library asset folder names.
- **Settings**: store runtime configuration such as run history, node limits, and trace retention.

Repository operations are exposed through **IRepositoryService**, which handles upserts, deletions, and queries.

## Trace retention

Traces, informations, and the context snapshots stored on each run are debugging aids, and they make up most of the space the repository uses, so they are not kept forever. At the end of every run, SharpOMatic cleans up everything older than the **Trace Retention (days)** setting, across every workflow and run rather than only the run that just finished:

- Traces and informations are **deleted**.
- A run's **InputContext** and **OutputContext** are **cleared**. The run record itself is kept, so its status, timings, message, error, model call count, and cost stay available. The run viewer simply shows no input or output context for it.

The setting is on the **Settings** page, is created with a default of **14** days, and takes effect at the end of the next run without a restart.

The cleanup removes records in small batches, each committed on its own, and stops after about **5 seconds** so it never holds up the end of a run for long. Anything left over is picked up at the end of the next run, so a large backlog, such as one built up before lowering the setting, drains over several runs rather than all at once.

A value of zero or less turns the cleanup off, so everything is kept indefinitely. Stream events, and the run records themselves, are not affected by this setting; they follow the separate run and conversation history limits. Conversations resume from their own checkpoint rather than from run contexts, so clearing run contexts does not affect a suspended conversation.

Age is measured from the time each record was created, so a long-running or suspended conversation can lose the older traces and run contexts of its earlier turns while it is still active.

The cleanup is done with a single delete and update per table, so the first cleanup on a database with a long history removes everything older than the setting in one operation. On a very large database, consider clearing that backlog yourself beforehand so each run only has a small amount to remove.
Workflows, connector instances, model instances, and evaluation configurations expose nullable **Created** and **Modified** timestamps. The repository sets both timestamps to the current UTC time when it creates a record. On later upserts it preserves **Created** and updates **Modified**. The fields remain nullable so databases upgraded from an earlier SharpOMatic version can retain existing records without assigning an inaccurate creation time; an updated legacy record receives **Modified**, while its unknown **Created** value remains null.

Assets have an existing required **Created** timestamp and a nullable **Modified** timestamp. The repository initializes **Modified** from **Created** and refreshes it on later upserts. For legacy assets without a stored **Modified** value, asset summaries and sorting fall back to **Created**.

## Configuration

Add one of the provider packages:

```powershell
dotnet add package SharpOMatic.Engine.Sqlite
# or
dotnet add package SharpOMatic.Engine.SqlServer
```

The demo server uses SQLite by default and stores the database file in the user's profile data.

```csharp
  builder.Services.AddSharpOMaticEngine()
      .AddSqliteRepository(
          connectionString: $"Data Source={Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "sharpomatic.db")}");
```

For SQL Server the connection string is pulled from appsettings.

```csharp
  builder.Services.AddSharpOMaticEngine()
      .AddSqlServerRepository(
          connectionString: builder.Configuration.GetConnectionString("SharpOMatic")!);
```

For local SQL Server testing with LocalDB you can use a connection string like this.

```text
Server=(localdb)\MSSQLLocalDB;Database=SharpOMatic;Integrated Security=true;TrustServerCertificate=true;MultipleActiveResultSets=true
```

## Upgrades

Entity Framework migrations are used to update the repository database schema and provide a transparent upgrade path.
By default, migrations are applied automatically on engine startup.
You can disable this by setting **ApplyMigrationsOnStartup** to **false**.
SQLite and SQL Server use separate provider-specific migration chains, each packaged with its provider extension package.
All persisted data types, such as workflows and metadata, have an embedded version number so that version changes can be detected on load and upgrades are applied automatically.
