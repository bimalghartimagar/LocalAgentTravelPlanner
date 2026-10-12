# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

### Build and Run

```bash
# Kill locked process before rebuilding (Windows)
powershell -Command "Stop-Process -Name LocalAgentTravelPlanner -Force -ErrorAction SilentlyContinue"

# Build entire solution
dotnet build LocalAgentTravelPlanner.sln

# Run console app (auto-detects provider)
dotnet run --project LocalAgentTravelPlanner.csproj

# Run with explicit provider
dotnet run --project LocalAgentTravelPlanner.csproj -- --provider anthropic
dotnet run --project LocalAgentTravelPlanner.csproj -- --provider ollama

# Run the Web API
dotnet run --project Api/LocalAgentTravelPlanner.Api.csproj
```

### Docker

```bash
# Build and run with docker-compose
docker compose up -d

# View logs
docker compose logs -f app

# Stop
docker compose down
```

Requires `.env` file — copy from `.env.example`:
```bash
cp .env.example .env
# Edit .env with your real keys
```

### Tests

```bash
# Run all unit tests
dotnet test Tests/LocalAgentTravelPlanner.Tests.csproj

# Run a single test class
dotnet test Tests/LocalAgentTravelPlanner.Tests.csproj --filter "FullyQualifiedName~BudgetToolsTests"

# Run a single test method
dotnet test Tests/LocalAgentTravelPlanner.Tests.csproj --filter "FullyQualifiedName~BudgetToolsTests.ValidateBudgetFit_WhenWithinBudget_ReturnsPass"

# Run evaluation/integration tests (requires LLM provider)
ENABLE_EVAL_TESTS=true dotnet test Tests/ --filter "Category=Evaluation"
```

### Configuration

Keys can be set via environment variables or `appsettings.json` / `appsettings.Development.json`:

| Key | Required | Source | Purpose |
|-----|----------|--------|---------|
| `ApiKey` | Yes (API enforced) | appsettings / env var | Authenticates API requests via `X-Api-Key` header |
| `ANTHROPIC_API_KEY` | No | appsettings / env var | Anthropic Claude API key. Falls back to Ollama if not set |
| `OLLAMA_HOST` | No | env var | Ollama endpoint (default: `http://localhost:11434`) |
| `ApiKeyFile` | No | appsettings | Path to file containing API key (Docker secrets) |
| `Conversations:Backend` | No | appsettings / env var | `Sqlite` (default) or `InMemory` |
| `ConnectionStrings:Conversations` | No | appsettings / env var | SQLite connection string. Defaults to `Data Source=conversations.db` |

Dev mode: `appsettings.Development.json` has `ApiKey: "dev-key-12345"` pre-configured.

## Architecture

### Projects

| Project | Type | Purpose |
|---------|------|---------|
| `LocalAgentTravelPlanner.csproj` | Console exe | Core agents, services, models, tools |
| `Api/` | ASP.NET Core Web API | REST + SSE endpoints, middleware, static web UI |
| `Tests/` | xUnit | Unit tests (Moq, FluentAssertions) + MEAI evaluation tests |

The Web API references the core project. The Tests project references the core project.

### Agent Pipeline

Sequential workflow powered by **Microsoft Agent Framework (MAF) 1.0.0-preview**:

```
User Request → Researcher → Planner → Accountant → Auditor → Aggregator → Output
```

Each agent is created by a static factory in `Agents/`, receives the full conversation history from all prior agents, and uses tools from `Tools/`.

- **Researcher** (`ResearcherAgentFactory`) — gathers destination data using `ResearchTools` and `TravelTools`
- **Planner** (`PlannerAgentFactory`) — builds day-by-day itinerary
- **Accountant** (`AccountantAgentFactory`) — calculates budget using `BudgetTools`
- **Auditor** (`AuditorAgentFactory`) — validates the plan on 6 criteria (Financial Integrity, Temporal Logic, Safety, Groundedness, Relevance, Completeness) using `AuditorTools`
- **Aggregator** (`AggregatorAgentFactory`) — synthesizes a polished final output

### Key Service: `TravelPlannerService`

`Services/TravelPlannerService.cs` wraps the entire workflow for reuse by the console app, Web API, or tests. It exposes:
- **One-shot (v1, unchanged):**
  - `PlanTravelAsync` — collects full output, tracks completed agents via `HashSet`, returns error on failure
  - `PlanTravelStreamingAsync` — yields `TravelPlanProgress` events with agent transitions via `ExecutorInvokedEvent`/`ExecutorCompletedEvent`
- **Conversation (multi-turn):**
  - `RouteAsync` — lightweight LLM classifier that maps `(history, newMessage)` to a `TurnRoute` enum (`Full` / `Replan` / `Rebudget` / `Reaudit` / `Clarify` / `OffTopic`). Falls back to `Full` on parse failure or LLM error
  - `ContinueConversationAsync` — runs one turn, mutates the `Conversation` in place on success, returns a `ConversationTurnResponse`
  - `ContinueConversationStreamingAsync` — streaming variant; yields `Routed`/`Starting`/`Processing`/`Completed`/`PlanFinal`/`Clarified` progress statuses
  - `AgentNamesFor(TurnRoute)` — static helper used by the controller to put the agent-list in the SSE `route` event payload

All variants filter empty `AgentRunUpdateEvent` data (MAF emits these during tool-calling turns). The conversation variants commit history + `LatestPlan` only after `WorkflowOutputEvent` — failures and cancellations leave the conversation untouched.

### Conversation Persistence (`Services/Conversations/`)

- `Conversation` aggregate (`Id`, `Title`, `History: List<ChatMessage>`, `LatestPlan`, `CreatedAt`, `LastActivity`) — `History` is user/assistant turns only, not per-agent chatter
- `IConversationStore` interface — `CreateAsync`, `GetAsync`, `UpdateAsync`, `DeleteAsync`, `ListAsync`
- `InMemoryConversationStore` — `ConcurrentDictionary`-backed, dev/test use; no TTL or eviction
- `SqliteConversationStore` — production default; idempotent schema (`CREATE TABLE IF NOT EXISTS`, `WITHOUT ROWID` on `Conversations`, FK cascade on `Messages`); WAL mode and `PRAGMA foreign_keys=ON` per connection; UTC `DateTime` round-trip via ISO 8601 (`"o"` format). Update uses replace-all-messages-inside-transaction semantics
- Backend selection in `Api/Program.cs` reads `Conversations:Backend` (defaults `Sqlite`) and `ConnectionStrings:Conversations` (defaults `Data Source=conversations.db`)

### Per-Conversation Lock (`Services/Conversations/ConversationLockService.cs`)

`IConversationLock.AcquireAsync(id, ct)` returns an `IAsyncDisposable` on success. Backed by a `ConcurrentDictionary<string, SemaphoreSlim>` keyed by conversation id; uses `WaitAsync(0)` so contention throws `ConversationBusyException` immediately rather than queuing. The controller maps that to HTTP 409 Conflict (POST: JSON body; SSE: 409 + JSON body written before any SSE preamble).

Process-local. For multi-instance deployments, swap the implementation for a Redis-backed distributed lock — interface stays the same.

### Provider Abstraction: `ChatClientFactory`

`Services/ChatClientFactory.cs` produces an `IChatClient` (Microsoft.Extensions.AI) from either:
- **Anthropic** (Claude): requires `ANTHROPIC_API_KEY`; auto-detected if key is present
- **Ollama** (local): default model `qwen2.5:7b`, endpoint from `OLLAMA_HOST` or `http://localhost:11434`

Auto-detection logic: if `ANTHROPIC_API_KEY` is set → use Anthropic; otherwise → use Ollama.

Note: `ChatClientFactory` reads env vars directly (`Environment.GetEnvironmentVariable`). The API bridges appsettings values into env vars in `Program.cs` so the factory picks them up.

#### Critical: `AnthropicOptionsInjector` middleware

Anthropic.SDK requires `ModelId` and `MaxOutputTokens` on every request, but MAF does not set these in `ChatOptions`. The `AnthropicOptionsInjector` (`DelegatingChatClient`) injects them as middleware:

```
FunctionInvocation → AnthropicOptionsInjector → AnthropicClient.Messages
```

Default `MaxOutputTokens`: 8192.

### Web API Endpoints

**One-shot (`Api/Controllers/TravelController.cs`):**

| Method | Route | Auth | Rate Limited | Description |
|--------|-------|------|-------------|-------------|
| `POST` | `/api/travel/plan` | API key | Yes (5/min) | Blocking — returns full plan as JSON |
| `GET` | `/api/travel/plan/stream` | API key | Yes (5/min) | SSE with per-agent events |
| `GET` | `/api/travel/health` | None | No | Provider availability check |

**Conversations (`Api/Controllers/ConversationsController.cs`):**

| Method | Route | Auth | Rate Limited | Description |
|--------|-------|------|-------------|-------------|
| `POST` | `/api/conversations` | API key | No | Create new; returns `{id, createdAt}` |
| `GET` | `/api/conversations` | API key | No | List summaries (sorted `LastActivity` desc) |
| `GET` | `/api/conversations/{id}` | API key | No | Full state: history + `latestPlan` |
| `DELETE` | `/api/conversations/{id}` | API key | No | Hard delete (cascade) |
| `POST` | `/api/conversations/{id}/messages` | API key | Yes (5/min) | Blocking turn — returns `{route, agentsRun, plan?, assistantReply?}` |
| `GET` | `/api/conversations/{id}/messages/stream` | API key | Yes (5/min) | SSE turn |

The SSE endpoints validate query params (10-2000 chars for `request`/`message`). They map MAF `ExecutorInvokedEvent`/`ExecutorCompletedEvent`/`ExecutorFailedEvent` to named events (`agent-start`, `content`, `agent-complete`, `error`, `complete`). Empty content chunks from tool-calling turns are filtered out.

The conversation SSE adds three events:
- `route` — `{route, agentsToRun}`, fires once after the router decides
- `plan-final` — `{plan}`, fires after a plan-changing turn (full markdown)
- `clarified` — `{reply}`, fires after a `Clarify` / `OffTopic` turn (right pane unchanged)

POST endpoints return HTTP 500 (not 200 with `Success=false`) when the pipeline fails. Second-turn-while-streaming returns HTTP 409 Conflict (POST: JSON; SSE: JSON body, no SSE preamble).

### Middleware Pipeline (`Api/Program.cs`)

```
Request → ForwardedHeaders → Serilog → HTTPS Redirect → ApiKeyMiddleware → RateLimiter → StaticFiles → Controllers
```

- **`ApiKeyMiddleware`** — validates `X-Api-Key` header. Skips static files and `/health`. Key loaded from `IConfiguration` (appsettings, env var, or file via `ApiKeyFile`). App fails to start if no key configured.
- **Rate limiter** — fixed window, 5 requests/min per IP on plan endpoints.
- **Serilog** — structured logging to console + rolling daily file (`logs/api-YYYYMMDD.log`, 14-day retention).
- **ForwardedHeaders** — trusts `X-Forwarded-For`/`X-Forwarded-Proto` from nginx for correct client IP.
- **HTTPS redirect** — production only (skipped in Development).

### Static Web UI (`Api/wwwroot/`)

| File | Purpose |
|------|---------|
| `index.html` | Three-pane layout (sidebar / chat / plan pane) + assistant-bubble `<template>` |
| `styles.css` | CSS Grid layout, responsive collapse <960px, assistant-bubble + mini-pipeline styles |
| `app.js` | SSE client, sidebar conversation CRUD, per-turn assistant bubble lifecycle, throttled plan rendering |

Served via `UseDefaultFiles()` + `UseStaticFiles()`. Uses `fetch + ReadableStream` (NOT EventSource) to consume SSE — avoids auto-reconnect restarting the pipeline.

Conversation state lives in `sessionStorage` (`conversationId`); sidebar list re-syncs from `GET /api/conversations` on load. Each assistant turn renders an assistant bubble with: route chip, mini 5-dot pipeline (dimmed for skipped agents), collapsible "Agent details" disclosure with per-agent panes, optional final reply for `Clarify` mode. Aggregator content streams live into the right pane at 100 ms throttle and snaps to the final markdown on `plan-final`.

### MAF Event Handling

MAF silently swallows agent errors — the workflow completes with empty output. Always listen for:
- `ExecutorFailedEvent` — individual agent failure; `evt.Data as Exception` for the error
- `WorkflowErrorEvent` — workflow-level failure; `evt.Data as Exception` for the error
- `AgentRunUpdateEvent` — streaming token from the current agent (**filter empty/null content**)
- `WorkflowOutputEvent` — signals workflow completion (break the loop)
- `ExecutorInvokedEvent` / `ExecutorCompletedEvent` — agent transition tracking

### Docker Deployment

```
Client → :80 nginx → :8080 Kestrel
```

- `Dockerfile` — multi-stage build (SDK → aspnet runtime), non-root user, port 8080, `/app/data` dir owned by appuser for the SQLite file
- `docker-compose.yml` — app + nginx services, health check, persistent log volume, persistent `app-data` volume mounted at `/app/data`, `ConnectionStrings__Conversations=Data Source=/app/data/conversations.db`
- `nginx/nginx.conf` — reverse proxy, security headers, SSE buffering disabled, rate limiting (10 req/s per IP)
- `.env.example` — documented config template

### Evaluation Tests (`Tests/Evaluation/AgentEvaluationTests.cs`)

Uses **MEAI** (`Microsoft.Extensions.AI.Evaluation.Quality`) for LLM-as-a-judge evaluation. Metrics: Coherence, Fluency, Relevance, Truth, Completeness, Groundedness. These are integration tests skipped by default — set `ENABLE_EVAL_TESTS=true` to enable. The `AIEVAL001` experimental warning is suppressed in the test project.

## Windows-specific Notes

- Never use `mkdir ... 2>nul` — it creates a file named `nul`. Use `powershell -Command "New-Item ..."` instead.
- `taskkill /F` syntax fails in git bash; use PowerShell `Stop-Process` to kill locked processes.
- Building while the exe is running causes a locked file error — kill the process first.
