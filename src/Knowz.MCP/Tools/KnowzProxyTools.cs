using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Knowz.MCP.Config;
using Knowz.MCP.Middleware;
using Knowz.MCP.Services;
using Knowz.MCP.Services.Session;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Knowz.MCP.Tools;

/// <summary>
/// MCP tools that delegate to IToolBackend.
/// Edition-specific backends share this protocol surface.
/// </summary>
[McpServerToolType]
public partial class KnowzProxyTools
{
    private readonly IToolBackend _backend;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<KnowzProxyTools> _logger;

    public KnowzProxyTools(
        IToolBackend backend,
        IHttpContextAccessor httpContextAccessor,
        ILogger<KnowzProxyTools> logger)
    {
        _backend = backend;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    private HttpContext GetHttpContext()
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext == null)
        {
            _logger.LogError("HttpContext is null in tool execution");
            throw new UnauthorizedAccessException("HttpContext not available");
        }
        return httpContext;
    }

    private static CallToolResult CreateInvalidArgumentsResult(string parameterName, string? message = null)
    {
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        error = message ?? $"The '{parameterName}' argument is required.",
                        code = "invalid_arguments"
                    })
                }
            ],
            IsError = true
        };
    }

    /// <summary>
    /// Shared required-arg guard (#847 / #592). A missing C# parameter with no default
    /// makes the MCP SDK marshaller throw ArgumentException before the tool runs.
    /// Default the parameter and return a structured tool error instead.
    /// </summary>
    private static bool TryRequireArg(
        [NotNullWhen(true)] string? value,
        string parameterName,
        [NotNullWhen(false)] out CallToolResult? error)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            error = null;
            return true;
        }

        error = CreateInvalidArgumentsResult(parameterName);
        return false;
    }

    private static bool TryRequireArg<T>(
        [NotNullWhen(true)] T[]? value,
        string parameterName,
        [NotNullWhen(false)] out CallToolResult? error)
    {
        if (value is { Length: > 0 })
        {
            error = null;
            return true;
        }

        error = CreateInvalidArgumentsResult(parameterName);
        return false;
    }

    private static int ClampLimit(int value, int defaultValue, int maxValue)
        => value <= 0 ? defaultValue : Math.Min(value, maxValue);

    private static int ClampPage(int value)
        => Math.Max(1, value);

    private string? GetSandboxVaultIdOrNull()
    {
        var raw = _httpContextAccessor.HttpContext?.GetSandboxVaultId();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static bool VaultIdsMatch(string left, string right)
    {
        var l = left.Trim();
        var r = right.Trim();
        if (Guid.TryParse(l, out var gl) && Guid.TryParse(r, out var gr))
            return gl == gr;
        return string.Equals(l, r, StringComparison.OrdinalIgnoreCase);
    }

    private static CallToolResult CreateSandboxViolationResult(string message) => new()
    {
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { error = message, code = "sandbox_vault_violation" }) }],
        IsError = true
    };

    private bool TryResolveStrictSandboxVaultArg(
        string? requestedVaultId,
        string parameterName,
        out string? effectiveVaultId,
        [NotNullWhen(false)] out CallToolResult? error,
        Func<string, CallToolResult>? formatError = null)
    {
        var sandboxVaultId = GetSandboxVaultIdOrNull();
        if (sandboxVaultId is not null)
        {
            if (!string.IsNullOrWhiteSpace(requestedVaultId) && !VaultIdsMatch(requestedVaultId, sandboxVaultId))
            {
                var msg = $"'{parameterName}' is outside the connection sandbox vault.";
                error = formatError?.Invoke(msg) ?? CreateSandboxViolationResult(msg);
                effectiveVaultId = null;
                return false;
            }

            effectiveVaultId = sandboxVaultId;
            error = null;
            return true;
        }

        effectiveVaultId = string.IsNullOrWhiteSpace(requestedVaultId) ? null : requestedVaultId.Trim();
        error = null;
        return true;
    }

    private const string ResearchVaultDescription =
        "Omit for authorized discovery across accessible tenant vaults. A connection default or sandbox can narrow scope. " +
        "Respect explicit and project routing. For one vault pass its GUID and set includeChildVaults to false.";

    private bool TryResolveResearchVault(
        string? requestedId,
        out string? effectiveId,
        [NotNullWhen(false)] out CallToolResult? error)
    {
        var context = GetHttpContext();
        if (!TryResolveStrictSandboxVaultArg(requestedId, "vaultId", out effectiveId, out error)) return false;
        effectiveId ??= context.GetDefaultVaultId();

        // A blank or malformed restriction must never turn into tenant-wide discovery.
        if ((requestedId is not null && string.IsNullOrWhiteSpace(requestedId)) ||
            (effectiveId is not null && (!Guid.TryParse(effectiveId, out var id) || id == Guid.Empty)))
        {
            error = CreateInvalidArgumentsResult("vaultId", "Supply a valid vaultId GUID or check the connection scope.");
            return false;
        }
        return true;
    }

    [McpServerTool(Name = "search_knowledge", Title = "Search Knowledge", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Search Knowz for decisions, architecture, implementation history, notes, files and prior work. Respect privacy, offline rules and agent consent. For authorized cross-project discovery, search directly without setup or listing vaults. Cite source vaults and focus follow-ups with vaultId. Search grants no write access. Supports filtering by tags and date range. Status, current, board, and ops questions are recency-prioritized server-side; pass startDate only when the user asked for a date range.")]
    public async Task<object> SearchKnowledge(
        [Description("Short, authorized search terms. Never include credentials. Send private source code only with authorization.")] string? query = null,
        [Description("Maximum number of results (default: 10)")] int limit = 10,
        [Description(ResearchVaultDescription)] string? vaultId = null,
        [Description("When searching within a vault, also include results from child vaults (default: true)")] bool includeChildVaults = true,
        [Description("Optional array of tag names to filter results")] string[]? tags = null,
        [Description("If true, require all tags (AND); if false, match any tag (OR). Default: false")] bool requireAllTags = false,
        [Description("Optional start date for filtering (ISO 8601 format, e.g., 2026-01-08T22:52:47+00:00)")] string? startDate = null,
        [Description("Optional end date for filtering (ISO 8601 format, e.g., 2026-01-08T22:52:47+00:00)")] string? endDate = null,
        [Description("Include vaults shared with this identity from other tenants. Only set true when the user explicitly asks to include shared vaults.")] bool includeSharedVaults = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(query, "query", out var missing)) return missing;

        if (!TryResolveResearchVault(vaultId, out var effectiveVaultId, out var error)) return error;
        var effectiveLimit = ClampLimit(limit, 10, 100);

        _logger.LogInformation("SDK Tool: search_knowledge - query length={Length}, limit={Limit}, vault={VaultId}, includeChildren={IncludeChildren}, includeShared={IncludeShared}, tags={Tags}",
            query.Length, effectiveLimit, effectiveVaultId ?? "accessible", includeChildVaults, includeSharedVaults, tags != null ? string.Join(",", tags) : "none");

        var args = new Dictionary<string, object>
        {
            ["query"] = query,
            ["limit"] = effectiveLimit,
            ["includeChildVaults"] = includeChildVaults,
            ["includeSharedVaults"] = includeSharedVaults
        };
        if (!string.IsNullOrEmpty(effectiveVaultId))
        {
            args["vaultId"] = effectiveVaultId;
        }
        if (tags != null && tags.Length > 0)
        {
            args["tags"] = tags;
            args["requireAllTags"] = requireAllTags;
        }
        if (!string.IsNullOrEmpty(startDate))
        {
            args["startDate"] = startDate;
        }
        if (!string.IsNullOrEmpty(endDate))
        {
            args["endDate"] = endDate;
        }

        return await _backend.ExecuteToolAsync("search_knowledge", args, cancellationToken);
    }

    [McpServerTool(Name = "advanced_search", Title = "Advanced Search", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Agentic-compatible advanced search over knowledge with deterministic source summaries. Use when a higher-quality answer needs inspectable evidence before synthesis.")]
    public async Task<object> AdvancedSearch(
        [Description("Natural language or exact search query")] string? query = null,
        [Description("Maximum number of results (default: 10)")] int limit = 10,
        [Description(ResearchVaultDescription)] string? vaultId = null,
        [Description("When searching within a vault, also include child vaults (default: true)")] bool includeChildVaults = true,
        [Description("Include shared vaults only when the user explicitly asks for them.")] bool includeSharedVaults = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(query, "query", out var missing)) return missing;

        if (!TryResolveResearchVault(vaultId, out var effectiveVaultId, out var error)) return error;

        var args = new Dictionary<string, object>
        {
            ["query"] = query,
            ["limit"] = ClampLimit(limit, 10, 100),
            ["includeChildVaults"] = includeChildVaults,
            ["includeSharedVaults"] = includeSharedVaults
        };
        if (!string.IsNullOrEmpty(effectiveVaultId))
        {
            args["vaultId"] = effectiveVaultId;
        }

        return await _backend.ExecuteToolAsync("advanced_search", args, cancellationToken);
    }

    [McpServerTool(Name = "list_matching_items", Title = "List Matching Items", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List or search matching knowledge items for Agentic collection workflows.")]
    public async Task<object> ListMatchingItems(
        [Description("Optional search query. When supplied, behaves like advanced_search.")] string? query = null,
        [Description("Page number when listing (default: 1)")] int page = 1,
        [Description("Items per page when listing (default: 20)")] int pageSize = 20,
        [Description("Maximum search results when query is supplied (default: 10)")] int limit = 10,
        [Description(ResearchVaultDescription)] string? vaultId = null,
        [Description("When scoped to a vault, include child vaults (default: true)")] bool includeChildVaults = true,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveResearchVault(vaultId, out var effectiveVaultId, out var error)) return error;

        var args = new Dictionary<string, object>
        {
            ["page"] = ClampPage(page),
            ["pageSize"] = ClampLimit(pageSize, 20, 100),
            ["limit"] = ClampLimit(limit, 10, 100),
            ["includeChildVaults"] = includeChildVaults
        };
        if (!string.IsNullOrWhiteSpace(query)) args["query"] = query;
        if (!string.IsNullOrEmpty(effectiveVaultId)) args["vaultId"] = effectiveVaultId;

        return await _backend.ExecuteToolAsync("list_matching_items", args, cancellationToken);
    }

    [McpServerTool(Name = "get_knowledge_item", Title = "Get Knowledge Item", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Get, fetch, read, open, view, or retrieve the full details of a specific knowledge item by its ID. Use when you have an ID and need the complete content, metadata, or related items. Also use to drill into a search result.")]
    public async Task<object> GetKnowledgeItem(
        [Description("Knowledge item GUID")] string? id = null,
        [Description("Include related knowledge items (default: false)")] bool includeRelated = false,
        [Description("Maximum number of related items to return (default: 10)")] int relatedLimit = 10,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(id, "id", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: get_knowledge_item - id={Id}, includeRelated={IncludeRelated}", id, includeRelated);

        var args = new Dictionary<string, object> { ["id"] = id };
        if (includeRelated)
        {
            args["includeRelated"] = true;
            args["relatedLimit"] = ClampLimit(relatedLimit, 10, 50);
        }
        return await _backend.ExecuteToolAsync("get_knowledge_item", args, cancellationToken);
    }

    [McpServerTool(Name = "list_topics", Title = "List Topics", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List, show, browse, display, or see all topics, categories, themes, or subject areas in the knowledge base. Use when asking 'what topics exist', 'show me categories', 'what's organized', or exploring the knowledge structure. Timestamps are in ISO 8601 format.")]
    public async Task<string> ListTopics(
        [Description("Maximum number of topics (default: 50)")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var effectiveLimit = ClampLimit(limit, 50, 200);
        _logger.LogInformation("SDK Tool: list_topics - limit={Limit}", effectiveLimit);

        var args = new Dictionary<string, object> { ["limit"] = effectiveLimit };
        return await _backend.ExecuteToolAsync("list_topics", args, cancellationToken);
    }

    [McpServerTool(Name = "get_topic_details", Title = "Get Topic Details", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Get, view, explore, or retrieve detailed information about a specific topic, category, or theme including all related knowledge items. Use when drilling into a topic, exploring a category, or seeing everything related to a subject.")]
    public async Task<object> GetTopicDetails(
        [Description("Topic GUID")] string? id = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(id, "id", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: get_topic_details - id={Id}", id);

        var args = new Dictionary<string, object> { ["id"] = id };
        return await _backend.ExecuteToolAsync("get_topic_details", args, cancellationToken);
    }

    [McpServerTool(Name = "list_vaults", Title = "List Vaults", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List, show, browse, display, or see all vaults, workspaces, projects, or collections available. Use when asking 'what vaults exist', 'show my projects', 'which workspaces', or exploring what's accessible. May be filtered if connection is scoped to a specific vault. Timestamps are in ISO 8601 format.")]
    public async Task<string> ListVaults(
        [Description("Include item counts (default: false)")] bool includeStats = false,
        [Description("Include vaults shared with this identity from other tenants. Only set true when the user explicitly asks to include shared vaults.")] bool includeSharedVaults = false,
        CancellationToken cancellationToken = default)
    {
        var httpContext = GetHttpContext();
        var sandboxVaultId = httpContext.GetSandboxVaultId();

        _logger.LogInformation("SDK Tool: list_vaults - includeStats={IncludeStats}, includeShared={IncludeShared}, sandboxed={IsSandboxed}",
            includeStats, includeSharedVaults, sandboxVaultId != null);

        var args = new Dictionary<string, object>
        {
            ["includeStats"] = includeStats,
            ["includeSharedVaults"] = includeSharedVaults
        };

        if (!string.IsNullOrEmpty(sandboxVaultId))
        {
            args["vaultId"] = sandboxVaultId;
        }

        return await _backend.ExecuteToolAsync("list_vaults", args, cancellationToken);
    }

    [McpServerTool(Name = "list_vault_contents", Title = "List Vault Contents", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List, show, browse, display, view, or see what's inside a vault, workspace, project, or collection. Use when asking 'what's in this vault', 'show me everything', 'list all items', 'recent additions', or browsing contents. Supports explicit shared vault IDs when the caller has a read grant. Supports filtering by tags, type (Note, Document, Transcript, Image, Video, Audio), and date range. Omit vaultId to discover accessible vaults when no connection default is configured. Vault ID may be overridden by connection settings.")]
    public async Task<string> ListVaultContents(
        [Description("Vault GUID (may be overridden by connection settings)")] string? vaultId = null,
        [Description("Also include items from child/sub-vaults (default: true)")] bool includeChildVaults = true,
        [Description("Maximum number of items (default: 100)")] int limit = 100,
        [Description("Optional array of tag names to filter results")] string[]? tags = null,
        [Description("If true, require all tags (AND); if false, match any tag (OR). Default: false")] bool requireAllTags = false,
        [Description("Optional knowledge type filter (Note, Document, Transcript, Image, Video, Audio)")] string? knowledgeType = null,
        [Description("Optional start date for filtering (ISO 8601 format, e.g., 2026-01-08T22:52:47+00:00)")] string? startDate = null,
        [Description("Optional end date for filtering (ISO 8601 format, e.g., 2026-01-08T22:52:47+00:00)")] string? endDate = null,
        CancellationToken cancellationToken = default)
    {
        var httpContext = GetHttpContext();
        var effectiveVaultId = httpContext.ResolveVaultId(vaultId);

        if (string.IsNullOrEmpty(effectiveVaultId))
        {
            // Discovery works for both hosted and self-hosted backends, using the same
            // access-controlled listing as list_vaults. Shared vaults remain explicit opt-in.
            return await ListVaults(cancellationToken: cancellationToken);
        }

        var effectiveLimit = ClampLimit(limit, 100, 500);
        _logger.LogInformation("SDK Tool: list_vault_contents - vaultId={VaultId}, includeChildren={IncludeChildren}, limit={Limit}, tags={Tags}",
            effectiveVaultId, includeChildVaults, effectiveLimit, tags != null ? string.Join(",", tags) : "none");

        var args = new Dictionary<string, object> { ["vaultId"] = effectiveVaultId, ["includeChildVaults"] = includeChildVaults, ["limit"] = effectiveLimit };
        if (tags != null && tags.Length > 0)
        {
            args["tags"] = tags;
            args["requireAllTags"] = requireAllTags;
        }
        if (!string.IsNullOrEmpty(knowledgeType))
        {
            args["knowledgeType"] = knowledgeType;
        }
        if (!string.IsNullOrEmpty(startDate))
        {
            args["startDate"] = startDate;
        }
        if (!string.IsNullOrEmpty(endDate))
        {
            args["endDate"] = endDate;
        }
        return await _backend.ExecuteToolAsync("list_vault_contents", args, cancellationToken);
    }

    [McpServerTool(Name = "find_entities", Title = "Find Entities", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Find, list, discover, or look up people, names, authors, contributors, places, locations, companies, organizations, events, dates, or any named entities mentioned anywhere in the knowledge base. Use when asking 'who', 'where', 'when', or looking for specific named things.")]
    public async Task<object> FindEntities(
        [Description("Type of entity to find (person, location, event)")] string? entityType = null,
        [Description("Optional search query to filter entity names")] string? query = null,
        [Description("Maximum results (default: 50)")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(entityType, "entityType", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: find_entities - entityType={EntityType}, query={Query}", entityType, query);

        var args = new Dictionary<string, object> { ["entityType"] = entityType, ["limit"] = ClampLimit(limit, 50, 200) };
        if (!string.IsNullOrEmpty(query))
        {
            args["query"] = query;
        }
        if (GetSandboxVaultIdOrNull() is { } sandboxVaultId)
        {
            args["vaultId"] = sandboxVaultId;
        }
        return await _backend.ExecuteToolAsync("find_entities", args, cancellationToken);
    }

    [McpServerTool(Name = "ask_question", Title = "Ask Question", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Answer any question, explain something, help understand, analyze, summarize, compare, or reason about code, documentation, architecture, decisions, or knowledge. Use for 'what is', 'how does', 'why', 'explain', 'tell me about', 'help me understand', or any inquiry requiring AI-powered reasoning with source references. Enable researchMode for complex questions needing thorough analysis.")]
    public async Task<object> AskQuestion(
        [Description("The question to ask about your knowledge base (required)")] string? question = null,
        [Description("Hosted only, instead of vaultId. Use a vaultId on self-hosted or sandboxed connections.")] string? vaultName = null,
        [Description(ResearchVaultDescription)] string? vaultId = null,
        [Description("When scoped to a vault, also search child vaults (default: true)")] bool includeChildVaults = true,
        [Description("Optional conversation ID for multi-turn dialogue")] string? conversationId = null,
        [Description("Enable creative/adaptive reasoning mode")] bool creativeMode = false,
        [Description("Enable research mode for comprehensive, detailed answers with higher token limits (8000+). Use this for complex questions requiring thorough analysis.")] bool researchMode = false,
        [Description("Include vaults shared with this identity from other tenants. Only set true when the user explicitly asks to include shared vaults.")] bool includeSharedVaults = false,
        CancellationToken cancellationToken = default)
    {
        // Issue #592 / KNOWZ-DEV-1M2: a required C# parameter makes the MCP SDK marshaller
        // throw ArgumentException before this method runs. McpServerImpl then logs
        // ToolCallError at Error ("ask_question threw an unhandled exception"), which
        // Sentry records as a Sentry Error. Default the parameter and return a structured
        // tool error instead -- never throw for a missing client argument.
        if (!TryRequireArg(question, "question", out var missing)) return missing;

        string? effectiveVaultId = null;
        if (vaultName is not null)
        {
            if (string.IsNullOrWhiteSpace(vaultName) || vaultId is not null)
                return CreateInvalidArgumentsResult("vaultName", "Supply either a vaultId or a non-empty vaultName.");
            if (GetSandboxVaultIdOrNull() is not null)
                return CreateSandboxViolationResult("Use the connection sandbox vaultId instead of a vault name.");
        }
        else if (!TryResolveResearchVault(vaultId, out effectiveVaultId, out var error)) return error;

        _logger.LogInformation("SDK Tool: ask_question - question length={Length}, vaultName={VaultName}, vaultId={VaultId}, includeChildren={IncludeChildren}, includeShared={IncludeShared}, researchMode={ResearchMode}",
            question.Length, vaultName, effectiveVaultId, includeChildVaults, includeSharedVaults, researchMode);

        var args = new Dictionary<string, object>
        {
            ["question"] = question,
            ["creativeMode"] = creativeMode,
            ["researchMode"] = researchMode,
            ["includeChildVaults"] = includeChildVaults,
            ["includeSharedVaults"] = includeSharedVaults
        };

        if (!string.IsNullOrEmpty(effectiveVaultId))
        {
            args["vaultId"] = effectiveVaultId;
        }
        else if (!string.IsNullOrEmpty(vaultName))
        {
            args["vaultName"] = vaultName;
        }

        if (!string.IsNullOrEmpty(conversationId))
        {
            args["conversationId"] = conversationId;
        }
        return await _backend.ExecuteToolAsync("ask_question", args, cancellationToken);
    }

    [McpServerTool(Name = "create_knowledge", Title = "Create Knowledge", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Save, store, create, add, remember, document, record, write, persist, or capture any information, notes, decisions, learnings, specs, documentation, or content for later retrieval. Use when the user wants to save something, document a decision, create a note, or store information. AI processing (summarization, entity extraction) runs automatically. Set enrichment=false for cheap ingest that skips summarization and entity extraction while still chunking and indexing for search.")]
    public async Task<string> CreateKnowledge(
        [Description("Content of the knowledge item (optional if file attachments will be added separately)")] string? content = null,
        [Description("Title for the knowledge item (optional)")] string? title = null,
        [Description("Knowledge type: Note, Document, Transcript, Image, Video, Audio (default: Note)")] string knowledgeType = "Note",
        [Description("Optional vault ID to store the item (defaults to tenant's default vault)")] string? vaultId = null,
        [Description("Optional topic ID to associate with")] string? topicId = null,
        [Description("Optional array of tag names to apply")] string[]? tags = null,
        [Description("Optional source/reference for the content")] string? source = null,
        [Description("Enable AI enrichment (default: true). False skips summarization and entity extraction while keeping chunking and indexing for search.")] bool enrichment = true,
        CancellationToken cancellationToken = default)
    {
        var httpContext = GetHttpContext();
        var sandboxVaultId = httpContext.GetSandboxVaultId();
        if (!string.IsNullOrWhiteSpace(sandboxVaultId)
            && !string.IsNullOrWhiteSpace(vaultId)
            && !VaultIdsMatch(vaultId, sandboxVaultId))
        {
            return JsonSerializer.Serialize(new
            {
                error = "'vaultId' is outside the connection sandbox vault.",
                code = "sandbox_vault_violation"
            });
        }

        var effectiveVaultId = httpContext.ResolveVaultId(vaultId);

        _logger.LogInformation("SDK Tool: create_knowledge - title={Title}, type={Type}, vault={VaultId}",
            title ?? "(untitled)", knowledgeType, effectiveVaultId ?? "default");

        var args = new Dictionary<string, object>
        {
            ["knowledgeType"] = knowledgeType,
            ["enrichment"] = enrichment
        };

        if (!string.IsNullOrEmpty(content))
        {
            args["content"] = content;
        }
        if (!string.IsNullOrEmpty(title))
        {
            args["title"] = title;
        }
        if (!string.IsNullOrEmpty(effectiveVaultId))
        {
            args["vaultId"] = effectiveVaultId;
        }
        if (!string.IsNullOrEmpty(topicId))
        {
            args["topicId"] = topicId;
        }
        if (tags != null && tags.Length > 0)
        {
            args["tags"] = tags;
        }
        if (!string.IsNullOrEmpty(source))
        {
            args["source"] = source;
        }

        return await _backend.ExecuteToolAsync("create_knowledge", args, cancellationToken);
    }

    [McpServerTool(Name = "create_vault", Title = "Create Vault", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Create a new vault, workspace, project, or collection to organize knowledge. Supports creating child vaults under an existing parent vault for hierarchical organization.")]
    public async Task<object> CreateVault(
        [Description("Name for the new vault (required)")] string? name = null,
        [Description("Optional description of the vault's purpose")] string? description = null,
        [Description("Optional parent vault ID to create a child vault")] string? parentVaultId = null,
        [Description("Optional vault type: GeneralKnowledge, Business, Product, CodeBase, DailyDiary, QuestionAnswer, PersonBound, LocationBound")] string? vaultType = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(name, "name", out var missing)) return missing;

        var httpContext = GetHttpContext();
        var sandboxVaultId = httpContext.GetSandboxVaultId();

        if (!string.IsNullOrWhiteSpace(sandboxVaultId))
        {
            if (!string.IsNullOrWhiteSpace(parentVaultId) && !VaultIdsMatch(parentVaultId, sandboxVaultId))
            {
                return CreateSandboxViolationResult("'parentVaultId' is outside the connection sandbox vault.");
            }
            parentVaultId = sandboxVaultId.Trim();
        }

        _logger.LogInformation("SDK Tool: create_vault - name={Name}, parentVaultId={ParentVaultId}, vaultType={VaultType}",
            name, parentVaultId ?? "none", vaultType ?? "default");

        var args = new Dictionary<string, object> { ["name"] = name };
        if (!string.IsNullOrEmpty(description))
        {
            args["description"] = description;
        }
        if (!string.IsNullOrEmpty(parentVaultId))
        {
            args["parentVaultId"] = parentVaultId;
        }
        if (!string.IsNullOrEmpty(vaultType))
        {
            args["vaultType"] = vaultType;
        }

        return await _backend.ExecuteToolAsync("create_vault", args, cancellationToken);
    }

    [McpServerTool(Name = "update_knowledge", Title = "Update Knowledge", ReadOnly = false, Destructive = true, OpenWorld = false)]
    [Description("Replace content, title, tags, or metadata of an existing knowledge item. Use when overwriting a document with entirely new content, changing tags, or moving items between vaults. All fields except ID are optional for partial updates. AI re-processing is triggered if content changes. Set enrichment=false to skip summarization and entity extraction while still chunking and indexing the changed content for search.")]
    public async Task<object> UpdateKnowledge(
        [Description("Knowledge item ID (required)")] string? id = null,
        [Description("Updated content (optional)")] string? content = null,
        [Description("Updated title (optional)")] string? title = null,
        [Description("Move to different vault (optional)")] string? vaultId = null,
        [Description("Change associated topic (optional)")] string? topicId = null,
        [Description("Replace tags (optional)")] string[]? tags = null,
        [Description("Update source/reference (optional)")] string? source = null,
        [Description("Enable AI enrichment (default: true). False skips summarization and entity extraction while keeping chunking and indexing for search.")] bool enrichment = true,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(id, "id", out var missing)) return missing;

        var httpContext = GetHttpContext();
        var sandboxVaultId = httpContext.GetSandboxVaultId();
        if (!string.IsNullOrWhiteSpace(sandboxVaultId)
            && !string.IsNullOrWhiteSpace(vaultId)
            && !VaultIdsMatch(vaultId, sandboxVaultId))
        {
            return CreateSandboxViolationResult("'vaultId' is outside the connection sandbox vault.");
        }

        var effectiveVaultId = !string.IsNullOrEmpty(vaultId) ? httpContext.ResolveVaultId(vaultId) : null;

        _logger.LogInformation("SDK Tool: update_knowledge - id={Id}, hasContent={HasContent}, hasTitle={HasTitle}",
            id, content != null, title != null);

        var args = new Dictionary<string, object> { ["id"] = id, ["enrichment"] = enrichment };

        if (!string.IsNullOrEmpty(content))
        {
            args["content"] = content;
        }
        if (!string.IsNullOrEmpty(title))
        {
            args["title"] = title;
        }
        if (!string.IsNullOrEmpty(effectiveVaultId))
        {
            args["vaultId"] = effectiveVaultId;
        }
        if (!string.IsNullOrEmpty(topicId))
        {
            args["topicId"] = topicId;
        }
        if (tags != null)
        {
            args["tags"] = tags;
        }
        if (!string.IsNullOrEmpty(source))
        {
            args["source"] = source;
        }

        return await _backend.ExecuteToolAsync("update_knowledge", args, cancellationToken);
    }

    [McpServerTool(Name = "amend_knowledge", Title = "Amend Knowledge", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("DEPRECATED (removal no earlier than 2026-08-01). Use amend_knowledge_async instead. This tool now returns immediately with { status: 'queued', amendRequestId, message } and the amendment is applied in the background. Poll via get_amend_request_status. Apply a natural language edit instruction to an existing knowledge item — add a section, update part of the content, remove a paragraph, fix information, or make any incremental change — without replacing the entire content.")]
    public async Task<object> AmendKnowledge(
        [Description("Knowledge item ID (required)")] string? id = null,
        [Description("Natural language instruction describing what to change, add, or remove from the existing content")] string? instruction = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(id, "id", out var missing)) return missing;
        if (!TryRequireArg(instruction, "instruction", out missing)) return missing;

        _logger.LogInformation("SDK Tool: amend_knowledge (DEPRECATED shim) - id={Id}, instructionLength={Length}",
            id, instruction.Length);

        var args = new Dictionary<string, object>
        {
            ["id"] = id,
            ["instruction"] = instruction
        };

        return await _backend.ExecuteToolAsync("amend_knowledge", args, cancellationToken);
    }

    [McpServerTool(Name = "bulk_get_knowledge_items", Title = "Bulk Get Knowledge Items", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Get, fetch, or retrieve multiple knowledge items at once by their IDs. Use when you need to load several items efficiently, compare multiple documents, or gather context from multiple sources. Maximum 100 IDs per request.")]
    public async Task<object> BulkGetKnowledgeItems(
        [Description("Array of knowledge item GUIDs to fetch (required, max 100)")] string[]? ids = null,
        [Description("Include related knowledge items for each (default: false)")] bool includeRelated = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(ids, "ids", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: bulk_get_knowledge_items - count={Count}, includeRelated={IncludeRelated}",
            ids.Length, includeRelated);

        var args = new Dictionary<string, object>
        {
            ["ids"] = ids,
            ["includeRelated"] = includeRelated
        };

        return await _backend.ExecuteToolAsync("bulk_get_knowledge_items", args, cancellationToken);
    }

    [McpServerTool(Name = "create_inbox_item", Title = "Create Inbox Item", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Save something to the inbox for later review. Inbox items are staging content that hasn't been committed to a knowledge vault yet -- useful for recommendations, things to follow up on, uncertain items, or quick captures that need processing later. Supports optional file attachments via pre-uploaded FileRecord IDs.")]
    public async Task<object> CreateInboxItem(
        [Description("Text content for the inbox item (required)")] string? body = null,
        [Description("Optional array of FileRecord GUIDs for pre-uploaded files to attach")] string[]? fileRecordIds = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(body, "body", out var missing)) return missing;

        if (GetSandboxVaultIdOrNull() is not null)
        {
            return CreateSandboxViolationResult("create_inbox_item is not allowed on a vault-sandboxed MCP connection.");
        }

        _logger.LogInformation("SDK Tool: create_inbox_item - bodyLength={Length}, fileCount={FileCount}",
            body.Length, fileRecordIds?.Length ?? 0);

        var args = new Dictionary<string, object>
        {
            ["body"] = body
        };
        if (fileRecordIds != null && fileRecordIds.Length > 0)
        {
            args["fileRecordIds"] = fileRecordIds;
        }

        return await _backend.ExecuteToolAsync("create_inbox_item", args, cancellationToken);
    }

    [McpServerTool(Name = "attach_files", Title = "Attach Files", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Attach one or more pre-uploaded files to an existing knowledge item or inbox item. Files must be uploaded first via the file upload API. Triggers AI processing (OCR, transcription, entity extraction) for knowledge item attachments.")]
    public async Task<object> AttachFiles(
        [Description("ID of the knowledge item or inbox item to attach files to (required)")] string? targetId = null,
        [Description("Type of target: 'knowledge' or 'inbox' (required)")] string? targetType = null,
        [Description("Array of FileRecord GUIDs to attach (required, 1-100 files)")] string[]? fileRecordIds = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(targetId, "targetId", out var missing)) return missing;
        if (!TryRequireArg(targetType, "targetType", out missing)) return missing;
        if (!TryRequireArg(fileRecordIds, "fileRecordIds", out missing)) return missing;

        if (GetSandboxVaultIdOrNull() is not null && string.Equals(targetType.Trim(), "inbox", StringComparison.OrdinalIgnoreCase))
        {
            return CreateSandboxViolationResult("Attaching files to inbox items is not allowed on a vault-sandboxed MCP connection.");
        }

        _logger.LogInformation("SDK Tool: attach_files - targetType={TargetType}, targetId={TargetId}, fileCount={FileCount}",
            targetType, targetId, fileRecordIds.Length);

        var args = new Dictionary<string, object>
        {
            ["targetId"] = targetId,
            ["targetType"] = targetType,
            ["fileRecordIds"] = fileRecordIds
        };

        return await _backend.ExecuteToolAsync("attach_files", args, cancellationToken);
    }

    [McpServerTool(Name = "upload_file", Title = "Upload File", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Upload a file's bytes into Knowz. Provide content as base64 in 'contentBase64' — this tool does NOT read files from disk and accepts no file path. Inline uploads are capped at 8 MB decoded; for larger files use the HTTP chunked upload API and then attach_files. Choose 'target': 'knowledge' attaches to an existing knowledge item (needs targetId) and queues AI processing; 'new-knowledge' creates a knowledge item in a vault (needs vaultId) and queues AI processing; 'inbox' creates an inbox item for later triage (no AI processing); 'standalone' stores an unattached file with no AI processing.")]
    public async Task<object> UploadFile(
        [Description("File name including extension, e.g. 'design-notes.pdf' (required). No path separators.")] string? fileName = null,
        [Description("Base64-encoded file bytes (required). Max 8 MB decoded.")] string? contentBase64 = null,
        [Description("Where the file goes (required): 'knowledge', 'new-knowledge', 'inbox', or 'standalone'")] string? target = null,
        [Description("MIME type, e.g. 'application/pdf'. Inferred from the file extension when omitted.")] string? contentType = null,
        [Description("Existing knowledge item GUID. Required for target='knowledge', rejected otherwise.")] string? targetId = null,
        [Description("Vault GUID for the new knowledge item. Required for target='new-knowledge', rejected otherwise.")] string? vaultId = null,
        [Description("Title for the created knowledge or inbox item. Defaults to the file name.")] string? title = null,
        [Description("Optional attachment description stored on the file link.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(fileName, "fileName", out var missing)) return missing;
        if (!TryRequireArg(contentBase64, "contentBase64", out missing)) return missing;
        if (!TryRequireArg(target, "target", out missing)) return missing;

        var sandboxVaultId = GetSandboxVaultIdOrNull();
        if (sandboxVaultId is not null)
        {
            var normalizedTarget = target.Trim().ToLowerInvariant();
            if (normalizedTarget is "inbox" or "standalone")
            {
                return CreateSandboxViolationResult($"target='{normalizedTarget}' is not allowed on a vault-sandboxed MCP connection.");
            }
            if (normalizedTarget == "new-knowledge")
            {
                if (!string.IsNullOrWhiteSpace(vaultId) && !VaultIdsMatch(vaultId, sandboxVaultId))
                {
                    return CreateSandboxViolationResult("'vaultId' is outside the connection sandbox vault.");
                }
                vaultId = sandboxVaultId;
            }
        }

        _logger.LogInformation(
            "SDK Tool: upload_file - target={Target}, fileName={FileName}, encodedLength={Length}",
            target,
            fileName,
            contentBase64.Length);

        var args = new Dictionary<string, object>
        {
            ["fileName"] = fileName,
            ["contentBase64"] = contentBase64,
            ["target"] = target
        };
        if (!string.IsNullOrEmpty(contentType)) args["contentType"] = contentType;
        if (!string.IsNullOrEmpty(targetId)) args["targetId"] = targetId;
        if (!string.IsNullOrEmpty(vaultId)) args["vaultId"] = vaultId;
        if (!string.IsNullOrEmpty(title)) args["title"] = title;
        if (!string.IsNullOrEmpty(description)) args["description"] = description;

        return await _backend.ExecuteToolAsync("upload_file", args, cancellationToken);
    }

    // Additional non-tool-attributed tools that were added after initial implementation

    [McpServerTool(Name = "count_knowledge", Title = "Count Knowledge", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Count how many knowledge items match specific criteria. Use for analytics, progress tracking, or understanding the scope of content. Supports filtering by type, title pattern, file pattern, and date range.")]
    public async Task<string> CountKnowledge(
        [Description("Optional knowledge type filter")] string? knowledgeType = null,
        [Description("Optional title pattern (supports * and ? wildcards)")] string? titlePattern = null,
        [Description("Optional file name pattern (supports * and ? wildcards)")] string? fileNamePattern = null,
        [Description("Optional start date (ISO 8601)")] string? startDate = null,
        [Description("Optional end date (ISO 8601)")] string? endDate = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("SDK Tool: count_knowledge");

        var args = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(knowledgeType)) args["knowledgeType"] = knowledgeType;
        if (!string.IsNullOrEmpty(titlePattern)) args["titlePattern"] = titlePattern;
        if (!string.IsNullOrEmpty(fileNamePattern)) args["fileNamePattern"] = fileNamePattern;
        if (!string.IsNullOrEmpty(startDate)) args["startDate"] = startDate;
        if (!string.IsNullOrEmpty(endDate)) args["endDate"] = endDate;
        if (GetSandboxVaultIdOrNull() is { } sandboxVaultId) args["vaultId"] = sandboxVaultId;

        return await _backend.ExecuteToolAsync("count_knowledge", args, cancellationToken);
    }

    [McpServerTool(Name = "get_statistics", Title = "Get Statistics", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Get aggregate statistics about the knowledge base including total items, breakdown by type, breakdown by vault, and date range of content.")]
    public async Task<string> GetStatistics(
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("SDK Tool: get_statistics");
        return await _backend.ExecuteToolAsync("get_statistics", new Dictionary<string, object>(), cancellationToken);
    }

    [McpServerTool(Name = "search_by_file_pattern", Title = "Search By File Pattern", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Search for knowledge items by file path pattern. Supports wildcards: * matches any characters, ? matches a single character. Example: '*.cs' finds all C# files, 'src/**/*.ts' finds TypeScript files under src.")]
    public async Task<object> SearchByFilePattern(
        [Description("File path pattern with wildcards (* and ?)")] string? pattern = null,
        [Description("If true, return only the count (default: false)")] bool countOnly = false,
        [Description("Maximum results (default: 50, max: 100)")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(pattern, "pattern", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: search_by_file_pattern - pattern={Pattern}", pattern);

        var args = new Dictionary<string, object>
        {
            ["pattern"] = pattern,
            ["countOnly"] = countOnly,
            ["limit"] = ClampLimit(limit, 50, 100)
        };

        return await _backend.ExecuteToolAsync("search_by_file_pattern", args, cancellationToken);
    }

    [McpServerTool(Name = "search_by_title_pattern", Title = "Search By Title Pattern", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Search for knowledge items by title pattern. Supports wildcards: * matches any characters, ? matches a single character.")]
    public async Task<object> SearchByTitlePattern(
        [Description("Title pattern with wildcards (* and ?)")] string? pattern = null,
        [Description("If true, return only the count (default: false)")] bool countOnly = false,
        [Description("Maximum results (default: 50, max: 100)")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(pattern, "pattern", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: search_by_title_pattern - pattern={Pattern}", pattern);

        var args = new Dictionary<string, object>
        {
            ["pattern"] = pattern,
            ["countOnly"] = countOnly,
            ["limit"] = ClampLimit(limit, 50, 100)
        };

        return await _backend.ExecuteToolAsync("search_by_title_pattern", args, cancellationToken);
    }

    [McpServerTool(Name = "add_comment", Title = "Add Comment", ReadOnly = false, Destructive = false, OpenWorld = false)]
    [Description("Add a comment or contribution to a knowledge item. Comments are included in the knowledge item's AI summary and search index. Use this to add notes, corrections, additional context, or answers to a knowledge item.")]
    public async Task<object> AddComment(
        [Description("Knowledge item GUID to comment on (required)")] string? knowledgeItemId = null,
        [Description("Comment text/body (required)")] string? body = null,
        [Description("Author name (defaults to 'AI Assistant')")] string? authorName = null,
        [Description("Optional parent comment ID for threaded replies")] string? parentCommentId = null,
        [Description("Optional sentiment label (e.g., 'positive', 'negative', 'neutral')")] string? sentiment = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(knowledgeItemId, "knowledgeItemId", out var missing)) return missing;
        if (!TryRequireArg(body, "body", out missing)) return missing;

        _logger.LogInformation("SDK Tool: add_comment - knowledgeItemId={Id}, bodyLength={Length}",
            knowledgeItemId, body.Length);

        var args = new Dictionary<string, object>
        {
            ["knowledgeItemId"] = knowledgeItemId,
            ["body"] = body,
            ["authorName"] = authorName ?? "AI Assistant"
        };

        if (!string.IsNullOrEmpty(parentCommentId))
            args["parentCommentId"] = parentCommentId;
        if (!string.IsNullOrEmpty(sentiment))
            args["sentiment"] = sentiment;

        return await _backend.ExecuteToolAsync("add_comment", args, cancellationToken);
    }

    [McpServerTool(Name = "list_comments", Title = "List Comments", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List all comments and contributions on a knowledge item. Returns threaded comments with replies, author names, and attachment counts. Use this to see what others have contributed or to check for existing answers before adding a new comment.")]
    public async Task<object> ListComments(
        [Description("Knowledge item GUID to list comments for (required)")] string? knowledgeItemId = null,
        [Description("Include nested replies (default: true)")] bool? includeReplies = null,
        [Description("Page number (default: 1)")] int? page = null,
        [Description("Page size (default: 20, max: 100)")] int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(knowledgeItemId, "knowledgeItemId", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: list_comments - knowledgeItemId={Id}", knowledgeItemId);

        var args = new Dictionary<string, object>
        {
            ["knowledgeItemId"] = knowledgeItemId
        };
        if (includeReplies.HasValue)
        {
            args["includeReplies"] = includeReplies.Value;
        }
        if (page.HasValue)
        {
            args["page"] = ClampPage(page.Value);
        }
        if (pageSize.HasValue)
        {
            args["pageSize"] = ClampLimit(pageSize.Value, 20, 100);
        }

        return await _backend.ExecuteToolAsync("list_comments", args, cancellationToken);
    }

    [McpServerTool(Name = "get_version_history", Title = "Get Version History", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("Get the version history and change log for a specific knowledge item. Shows what changed between versions, when, and why — including content diffs, change summaries, and line-level statistics. Use when the user asks about changes, edits, revisions, or history of a knowledge item.")]
    public async Task<object> GetVersionHistory(
        [Description("Knowledge item GUID to get version history for")] string? knowledgeId = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryRequireArg(knowledgeId, "knowledgeId", out var missing)) return missing;

        _logger.LogInformation("SDK Tool: get_version_history - knowledgeId={KnowledgeId}", knowledgeId);

        var args = new Dictionary<string, object> { ["knowledgeId"] = knowledgeId };
        return await _backend.ExecuteToolAsync("get_version_history", args, cancellationToken);
    }

    [McpServerTool(Name = "list_knowledge_items", Title = "List Knowledge Items", ReadOnly = true, Destructive = false, OpenWorld = false)]
    [Description("List knowledge items with pagination and sorting. Supports filtering by type, title/file patterns, and date range. Use for browsing or paginating through large result sets.")]
    public async Task<string> ListKnowledgeItems(
        [Description("Page number (1-based, default: 1)")] int page = 1,
        [Description("Items per page (1-100, default: 20)")] int pageSize = 20,
        [Description("Sort by: created, updated, title (default: created)")] string sortBy = "created",
        [Description("Sort direction: asc, desc (default: desc)")] string sortDirection = "desc",
        [Description("Optional knowledge type filter")] string? knowledgeType = null,
        [Description("Optional title pattern")] string? titlePattern = null,
        [Description("Optional file name pattern")] string? fileNamePattern = null,
        [Description("Optional start date (ISO 8601)")] string? startDate = null,
        [Description("Optional end date (ISO 8601)")] string? endDate = null,
        CancellationToken cancellationToken = default)
    {
        var effectivePage = ClampPage(page);
        var effectivePageSize = ClampLimit(pageSize, 20, 100);
        _logger.LogInformation("SDK Tool: list_knowledge_items - page={Page}, pageSize={PageSize}", effectivePage, effectivePageSize);

        var args = new Dictionary<string, object>
        {
            ["page"] = effectivePage,
            ["pageSize"] = effectivePageSize,
            ["sortBy"] = sortBy,
            ["sortDirection"] = sortDirection
        };
        if (!string.IsNullOrEmpty(knowledgeType)) args["knowledgeType"] = knowledgeType;
        if (!string.IsNullOrEmpty(titlePattern)) args["titlePattern"] = titlePattern;
        if (!string.IsNullOrEmpty(fileNamePattern)) args["fileNamePattern"] = fileNamePattern;
        if (!string.IsNullOrEmpty(startDate)) args["startDate"] = startDate;
        if (!string.IsNullOrEmpty(endDate)) args["endDate"] = endDate;
        if (GetSandboxVaultIdOrNull() is { } sandboxVaultId) args["vaultId"] = sandboxVaultId;

        return await _backend.ExecuteToolAsync("list_knowledge_items", args, cancellationToken);
    }
}
