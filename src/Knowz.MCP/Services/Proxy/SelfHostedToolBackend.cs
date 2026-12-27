using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
using Knowz.MCP.Config;
using Knowz.MCP.Middleware;

namespace Knowz.MCP.Services.Proxy;

/// <summary>
/// Self-hosted mode tool backend: maps MCP tool names to self-hosted REST API endpoints.
/// Unlike ProxyToolBackend (which calls a single /api/v1/mcp/tools/call endpoint),
/// this backend calls individual REST endpoints on the self-hosted API.
/// </summary>
public class SelfHostedToolBackend : IToolBackend
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SelfHostedToolBackend> _logger;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SearchConcurrencyByApiKey = new();

    private static readonly Dictionary<string, ToolMapping> ToolMappings = new()
    {
        ["search_knowledge"] = new(HttpMethod.Get, "/api/v1/search", null,
            new[] { "query", "limit", "vaultId", "includeChildVaults", "includeSharedVaults", "tags", "requireAllTags", "startDate", "endDate" },
            new Dictionary<string, string> { ["query"] = "q", ["includeChildVaults"] = "includeChildren" }),

        ["advanced_search"] = new(HttpMethod.Get, "/api/v1/search", null,
            new[] { "query", "limit", "vaultId", "includeChildVaults", "includeSharedVaults" },
            new Dictionary<string, string> { ["query"] = "q", ["includeChildVaults"] = "includeChildren" }),

        ["get_knowledge_item"] = new(HttpMethod.Get, "/api/v1/knowledge/{id}",
            new[] { "id" }, null, null),

        ["list_topics"] = new(HttpMethod.Get, "/api/v1/topics", null,
            new[] { "limit", "vaultId" }, null),

        ["get_topic_details"] = new(HttpMethod.Get, "/api/v1/topics/{id}",
            new[] { "id" }, new[] { "vaultId" }, null),

        ["list_vaults"] = new(HttpMethod.Get, "/api/v1/vaults", null,
            new[] { "includeStats", "includeSharedVaults" }, null),

        ["list_vault_contents"] = new(HttpMethod.Get, "/api/v1/vaults/{vaultId}/contents",
            new[] { "vaultId" },
            new[] { "includeChildVaults", "limit" },
            new Dictionary<string, string> { ["includeChildVaults"] = "includeChildren" }),

        ["find_entities"] = new(HttpMethod.Get, "/api/v1/entities", null,
            new[] { "entityType", "query", "limit", "vaultId" },
            new Dictionary<string, string> { ["entityType"] = "type", ["query"] = "q" }),

        ["ask_question"] = new(HttpMethod.Post, "/api/v1/ask", null, null,
            new Dictionary<string, string> { ["includeChildVaults"] = "includeDescendants" },
            new[] { "question", "vaultId", "researchMode", "includeSharedVaults", "includeChildVaults", "includeDescendants" }),

        ["create_knowledge"] = new(HttpMethod.Post, "/api/v1/knowledge", null, null,
            new Dictionary<string, string> { ["knowledgeType"] = "type" },
            new[] { "content", "title", "knowledgeType", "vaultId", "tags", "source", "enrichment" }),

        ["update_knowledge"] = new(HttpMethod.Put, "/api/v1/knowledge/{id}",
            new[] { "id" }, null, null,
            new[] { "content", "title", "tags", "source", "enrichment" }),

        ["create_vault"] = new(HttpMethod.Post, "/api/v1/vaults", null, null, null,
            new[] { "name", "description", "parentVaultId", "vaultType" }),

        ["create_inbox_item"] = new(HttpMethod.Post, "/api/v1/inbox", null, null, null,
            new[] { "body" }),

        // count_knowledge is NOT a mapping: /knowledge/stats is unfiltered, so a filtered
        // question got a tenant-wide total (the wrong-answer defect). It is a special-case branch
        // over GET /api/v1/knowledge?pageSize=1 reading totalItems. Spec: MCP_SelfHostedToolContract R10.

        ["get_statistics"] = new(HttpMethod.Get, "/api/v1/knowledge/stats", null,
            new[] { "vaultId" }, null),

        ["list_knowledge_items"] = new(HttpMethod.Get, "/api/v1/knowledge", null,
            // "vaultId" is forwarded so list_matching_items(vaultId) keeps its vault scope (R11).
            // list_knowledge_items itself never supplies it, so its query string is unchanged.
            new[] { "page", "pageSize", "sortBy", "sortDirection", "knowledgeType", "titlePattern", "fileNamePattern", "startDate", "endDate", "vaultId" },
            new Dictionary<string, string>
            {
                ["sortBy"] = "sort", ["sortDirection"] = "sortDir",
                ["knowledgeType"] = "type", ["titlePattern"] = "title", ["fileNamePattern"] = "fileName"
            }),

        ["search_by_file_pattern"] = new(HttpMethod.Get, "/api/v1/knowledge", null,
            new[] { "pattern", "limit", "vaultId" },
            new Dictionary<string, string> { ["pattern"] = "fileName", ["limit"] = "pageSize" }),

        ["search_by_title_pattern"] = new(HttpMethod.Get, "/api/v1/knowledge", null,
            new[] { "pattern", "limit", "vaultId" },
            new Dictionary<string, string> { ["pattern"] = "title", ["limit"] = "pageSize" }),

        ["add_comment"] = new(HttpMethod.Post, "/api/v1/knowledge/{knowledgeItemId}/comments",
            new[] { "knowledgeItemId" }, null, null,
            new[] { "body", "authorName", "parentCommentId", "sentiment" }),

        ["list_comments"] = new(HttpMethod.Get, "/api/v1/knowledge/{knowledgeItemId}/comments",
            new[] { "knowledgeItemId" }, null, null),

        // DEPRECATED — legacy synchronous path. Now a deprecation shim on the API side
        // that enqueues an async request. Removal no earlier than 2026-08-01.
        // Migrate to amend_knowledge_async. Spec: MCP_AmendKnowledge §1 Rule 2.
        ["amend_knowledge"] = new(HttpMethod.Post, "/api/v1/knowledge/{id}/amend",
            new[] { "id" }, null, null,
            new[] { "instruction" }),

        // amend_knowledge_async and get_amend_request_status had mappings to /amend-requests routes
        // that Knowz.SelfHosted.API does not expose — they surfaced raw 404s. Both are now in
        // SelfHostedToolVisibility.HiddenTools and degrade honestly before any HTTP call.

        ["get_version_history"] = new(HttpMethod.Get, "/api/v1/knowledge/{knowledgeId}/versions",
            new[] { "knowledgeId" }, null, null),
    };

    /// <summary>
    /// Tools dispatched through <see cref="ToolMappings"/>. Exposed for the R13 coverage guard —
    /// every declared [McpServerTool] must be in exactly one of this set, <see cref="SpecialCaseToolNames"/>,
    /// or SelfHostedToolVisibility.HiddenTools.
    /// </summary>
    public static IReadOnlySet<string> MappedToolNames { get; } =
        ToolMappings.Keys.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Tools handled by a bespoke branch in <see cref="ExecuteToolAsync"/> rather than a mapping,
    /// because a mapping cannot inject a constant query parameter, reshape a response, fan out, or
    /// speak multipart. Kept beside the dispatch chain it describes.
    /// </summary>
    public static IReadOnlySet<string> SpecialCaseToolNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "bulk_get_knowledge_items",
        "attach_files",
        "upload_file",
        "list_matching_items",
        "count_knowledge",
    };

    /// <summary>
    /// Every self-hosted API route template each tool can call, mappings and special cases alike.
    /// The route-manifest guard (R14) checks these against a checked-in snapshot of
    /// Knowz.SelfHosted.API so a renamed route fails a test instead of 404-ing in a customer's agent.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> SelfHostedRouteTemplates { get; } =
        BuildRouteTemplates();

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildRouteTemplates()
    {
        var templates = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (toolName, mapping) in ToolMappings)
            templates[toolName] = new[] { mapping.PathTemplate };

        templates["bulk_get_knowledge_items"] = new[] { "/api/v1/knowledge/{id}" };
        templates["attach_files"] = new[] { "/api/v1/knowledge/{id}", "/api/v1/files/{id}", "/api/v1/knowledge/{knowledgeId}/attachments" };
        templates["upload_file"] = new[] { "/api/v1/files/upload", "/api/v1/knowledge/{knowledgeId}/attachments" };
        templates["count_knowledge"] = new[] { "/api/v1/knowledge" };
        templates["list_matching_items"] = new[] { "/api/v1/knowledge", "/api/v1/search" };
        return templates;
    }

    public SelfHostedToolBackend(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IHttpContextAccessor httpContextAccessor,
        ILogger<SelfHostedToolBackend> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public async Task<string> ExecuteToolAsync(
        string toolName,
        Dictionary<string, object> arguments,
        CancellationToken cancellationToken = default)
    {
        // R6 — ahead of every other branch: a tool this edition cannot run must never reach the
        // network and must never answer "Unknown tool". Removal from ToolCollection means the SDK
        // will not dispatch these, but a client with a cached tool list still can.
        if (SelfHostedToolVisibility.HiddenTools.Contains(toolName))
        {
            _logger.LogInformation(
                "SelfHostedToolBackend: {ToolName} is hidden in self-hosted mode; degrading honestly", toolName);
            return JsonSerializer.Serialize(new
            {
                error = $"{toolName} is not available in Knowz Self-Hosted.",
                code = "unavailable_in_selfhosted",
                tool = toolName
            });
        }

        // Central ?vaultId= sandbox enforcement for self-hosted mode (B4-05).
        var (sandboxVaultId, effectiveArgs, sandboxError) = ValidateAndPrepareSandbox(toolName, arguments);
        if (sandboxError != null)
            return sandboxError;

        // The REST endpoint accepts only vault IDs. Dropping a requested name would widen the query.
        if (toolName == "ask_question" && effectiveArgs.ContainsKey("vaultName"))
            return JsonSerializer.Serialize(new
            {
                error = "Resolve the vault name and pass vaultId for self-hosted Q&A.",
                code = "invalid_arguments"
            });

        // The standalone API has a separate enrichment engine and cannot honor stage selection.
        // Reject before saving rather than silently running the LLM work the caller disabled.
        if (toolName is "create_knowledge" or "update_knowledge"
            && effectiveArgs.TryGetValue("enrichment", out var enrichment)
            && (enrichment is false || enrichment is JsonElement { ValueKind: JsonValueKind.False }))
        {
            return JsonSerializer.Serialize(new
            {
                error = "enrichment=false is unavailable in Knowz Self-Hosted. Use the platform proxy backend for retrieval-only ingest. No changes were saved.",
                code = "unavailable_in_selfhosted",
                tool = toolName,
                parameter = "enrichment"
            });
        }

        // Handle special-case tools that require custom logic (SpecialCaseToolNames mirrors this chain)
        if (toolName == "bulk_get_knowledge_items")
            return await ExecuteBulkGetAsync(effectiveArgs, sandboxVaultId, cancellationToken);

        if (toolName == "attach_files")
            return await ExecuteAttachFilesAsync(effectiveArgs, sandboxVaultId, cancellationToken);

        if (toolName == "upload_file")
            return await ExecuteUploadFileAsync(effectiveArgs, sandboxVaultId, cancellationToken);

        if (toolName == "count_knowledge")
            return await ExecuteCountKnowledgeAsync(effectiveArgs, sandboxVaultId, cancellationToken);

        if (toolName == "list_matching_items")
        {
            return await ExecuteToolAsync(
                effectiveArgs.ContainsKey("query") ? "advanced_search" : "list_knowledge_items",
                effectiveArgs,
                cancellationToken);
        }

        if (!ToolMappings.TryGetValue(toolName, out var mapping))
            return JsonSerializer.Serialize(new { error = $"Unknown tool: {toolName}" });

        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HttpContext available");
        var apiKey = context.Items["ApiKey"] as string
            ?? throw new InvalidOperationException("No API key available for self-hosted mode");

        var baseUrl = _configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured");

        var client = _httpClientFactory.CreateClient("McpApiClient");
        if (sandboxVaultId.HasValue && TryGetPreflightKnowledgeItemId(toolName, effectiveArgs, out var preflightItemId, out var requireAllVaults))
        {
            if (string.IsNullOrWhiteSpace(preflightItemId)
                || !await VerifyKnowledgeItemInSandboxAsync(client, baseUrl.TrimEnd('/'), apiKey, preflightItemId, sandboxVaultId.Value, cancellationToken, requireAllVaults))
            {
                return SandboxViolation(
                    "Requested knowledge item is outside the sandboxed vault scope.",
                    sandboxVaultId.Value);
            }
        }

        using var searchLease = IsSearchTool(toolName)
            ? await TryAcquireSearchLeaseAsync(apiKey, cancellationToken)
            : null;
        if (IsSearchTool(toolName) && searchLease == null)
        {
            var retryAfterSeconds = Math.Clamp(
                _configuration.GetValue<int?>("MCP:Search:RetryAfterSeconds") ?? 2,
                1,
                60);
            return JsonSerializer.Serialize(new
            {
                error = "mcp.search_concurrency_exceeded",
                status = 429,
                retryAfterSeconds,
                degraded = true,
                message = "Too many concurrent MCP knowledge searches for this API key. Retry after the indicated delay."
            });
        }

        // Build the URL with path parameters substituted
        var path = mapping.PathTemplate;
        if (mapping.PathParams != null)
        {
            foreach (var param in mapping.PathParams)
            {
                if (effectiveArgs.TryGetValue(param, out var value))
                    path = path.Replace($"{{{param}}}", Uri.EscapeDataString(value?.ToString() ?? ""));
            }
        }

        var url = $"{baseUrl.TrimEnd('/')}{path}";

        // Build query string for GET requests
        if (mapping.Method == HttpMethod.Get && mapping.QueryParams != null)
        {
            var queryParts = new List<string>();
            foreach (var param in mapping.QueryParams)
            {
                if (effectiveArgs.TryGetValue(param, out var value) && value != null)
                {
                    var queryName = mapping.ArgRenames?.GetValueOrDefault(param) ?? param;
                    var stringValue = value is JsonElement je ? je.ToString() : value.ToString();
                    if (!string.IsNullOrEmpty(stringValue))
                        queryParts.Add($"{HttpUtility.UrlEncode(queryName)}={HttpUtility.UrlEncode(stringValue)}");
                }
            }
            if (queryParts.Count > 0)
                url += "?" + string.Join("&", queryParts);
        }

        var request = new HttpRequestMessage(mapping.Method, url);
        ApplyCommonHeaders(request, apiKey, sandboxVaultId);

        // Build JSON body for POST/PUT requests
        if (mapping.Method != HttpMethod.Get && mapping.BodyParams != null)
        {
            var body = new Dictionary<string, object>();
            foreach (var param in mapping.BodyParams)
            {
                if (effectiveArgs.TryGetValue(param, out var value) && value != null)
                {
                    var bodyName = mapping.ArgRenames?.GetValueOrDefault(param) ?? param;
                    body[bodyName] = value;
                }
            }
            request.Content = new StringContent(
                JsonSerializer.Serialize(body),
                Encoding.UTF8,
                "application/json");
        }

        _logger.LogInformation("SelfHostedToolBackend: {Method} {Route} for tool {ToolName}",
            mapping.Method, mapping.PathTemplate, toolName);

        try
        {
            var response = await client.SendAsync(request, cancellationToken);

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("SelfHostedToolBackend: {ToolName} returned {StatusCode}: {Body}",
                    toolName, response.StatusCode, responseBody);
                var retryAfterSeconds = response.Headers.RetryAfter?.Delta?.TotalSeconds is double delta
                    ? (int)Math.Ceiling(delta)
                    : response.Headers.TryGetValues("Retry-After", out var values) && int.TryParse(values.FirstOrDefault(), out var parsed)
                        ? parsed
                        : (int?)null;
                return JsonSerializer.Serialize(new
                {
                    error = $"API returned {(int)response.StatusCode}",
                    status = (int)response.StatusCode,
                    retryAfterSeconds,
                    details = responseBody
                });
            }

            if (sandboxVaultId.HasValue)
            {
                if (toolName == "list_vaults")
                    return FilterListVaultsResponseForSandbox(responseBody, sandboxVaultId.Value);

                if (toolName == "get_knowledge_item")
                {
                    if (!TrySanitizeKnowledgeItemForSandbox(responseBody, sandboxVaultId.Value, out var sanitized))
                        return SandboxViolation("Requested knowledge item is outside the sandboxed vault scope.", sandboxVaultId.Value);
                    return sanitized;
                }

                if (toolName == "get_topic_details")
                    return FilterTopicDetailsResponseForSandbox(responseBody, sandboxVaultId.Value);
            }

            return string.IsNullOrWhiteSpace(responseBody) ? "{}" : responseBody;
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            _logger.LogError(ex, "SelfHostedToolBackend: {ToolName} timed out", toolName);
            return JsonSerializer.Serialize(new { error = $"Request for {toolName} timed out" });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "SelfHostedToolBackend: {ToolName} failed", toolName);
            return JsonSerializer.Serialize(new { error = $"Request for {toolName} failed: {ex.Message}" });
        }
    }

    private static bool IsSearchTool(string toolName) =>
        toolName is "search_knowledge" or "advanced_search";

    // graph_query's REST branch was removed with the tool itself: Knowz.SelfHosted.API exposes no
    // /api/v1/graph/* routes, so every op surfaced a raw 404. It is now in
    // SelfHostedToolVisibility.HiddenTools and degrades before any HTTP call (R6).

    private async Task<IDisposable?> TryAcquireSearchLeaseAsync(string apiKey, CancellationToken cancellationToken)
    {
        var maxConcurrent = Math.Clamp(
            _configuration.GetValue<int?>("MCP:Search:MaxConcurrentPerApiKey") ?? 2,
            1,
            10);
        var semaphore = SearchConcurrencyByApiKey.GetOrAdd(
            apiKey,
            _ => new SemaphoreSlim(maxConcurrent, maxConcurrent));

        if (await semaphore.WaitAsync(0, cancellationToken))
        {
            return new SemaphoreLease(semaphore);
        }

        _logger.LogWarning(
            "SelfHostedToolBackend: MCP search concurrency budget exceeded for the caller's API key; maxConcurrent={MaxConcurrent}",
            maxConcurrent);
        return null;
    }

    private sealed class SemaphoreLease : IDisposable
    {
        private readonly SemaphoreSlim _semaphore;
        private int _disposed;

        public SemaphoreLease(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _semaphore.Release();
            }
        }
    }

    private async Task<string> ExecuteBulkGetAsync(
        Dictionary<string, object> arguments,
        Guid? sandboxVaultId,
        CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HttpContext available");
        var apiKey = context.Items["ApiKey"] as string
            ?? throw new InvalidOperationException("No API key available for self-hosted mode");
        var baseUrl = (_configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured")).TrimEnd('/');

        if (!arguments.TryGetValue("ids", out var idsObj) || idsObj == null)
            return JsonSerializer.Serialize(new { error = "ids parameter is required" });

        // Parse the ids - could be a JsonElement array or a List
        var ids = new List<string>();
        if (idsObj is JsonElement je && je.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in je.EnumerateArray())
                ids.Add(item.GetString() ?? item.ToString());
        }
        else if (idsObj is IEnumerable<object> enumerable)
        {
            ids.AddRange(enumerable.Select(o => o.ToString()!));
        }
        else
        {
            ids.Add(idsObj.ToString()!);
        }

        // Limit to 100 items
        if (ids.Count > 100)
            ids = ids.Take(100).ToList();

        var client = _httpClientFactory.CreateClient("McpApiClient");
        var results = new List<object>();

        // Process in batches of 10 (parallel within each batch)
        foreach (var batch in ids.Chunk(10))
        {
            var tasks = batch.Select(async id =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get,
                    $"{baseUrl}/api/v1/knowledge/{Uri.EscapeDataString(id)}");
                ApplyCommonHeaders(request, apiKey, sandboxVaultId);

                try
                {
                    var response = await client.SendAsync(request, cancellationToken);
                    var body = await response.Content.ReadAsStringAsync(cancellationToken);
                    if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(body))
                    {
                        if (sandboxVaultId.HasValue)
                        {
                            if (!TrySanitizeKnowledgeItemForSandbox(body, sandboxVaultId.Value, out var sanitized))
                            {
                                return (object)new
                                {
                                    id,
                                    error = "Requested knowledge item is outside the sandboxed vault scope.",
                                    code = "sandbox_vault_violation"
                                };
                            }

                            return JsonSerializer.Deserialize<object>(sanitized);
                        }

                        return JsonSerializer.Deserialize<object>(body);
                    }
                    return (object)new { id, error = $"HTTP {(int)response.StatusCode}" };
                }
                catch (Exception ex)
                {
                    return (object)new { id, error = ex.Message };
                }
            });

            var batchResults = await Task.WhenAll(tasks);
            results.AddRange(batchResults.Where(r => r != null)!);
        }

        return JsonSerializer.Serialize(results);
    }

    private async Task<string> ExecuteUploadFileAsync(
        Dictionary<string, object> arguments,
        Guid? sandboxVaultId,
        CancellationToken cancellationToken)
    {
        var fileName = GetStringArgument(arguments, "fileName");
        if (string.IsNullOrWhiteSpace(fileName))
            return JsonSerializer.Serialize(new { error = "fileName is required" });
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..", StringComparison.Ordinal))
            return JsonSerializer.Serialize(new { error = "fileName must not contain path separators or '..' path segments" });

        var contentBase64 = GetStringArgument(arguments, "contentBase64");
        if (string.IsNullOrWhiteSpace(contentBase64))
            return JsonSerializer.Serialize(new { error = "contentBase64 is required and must contain non-empty file bytes" });

        var target = GetStringArgument(arguments, "target")?.Trim().ToLowerInvariant();
        var validTargets = new[] { "knowledge", "new-knowledge", "inbox", "standalone" };
        if (string.IsNullOrWhiteSpace(target) || !validTargets.Contains(target))
            return JsonSerializer.Serialize(new { error = "target is required and must be one of: knowledge, new-knowledge, inbox, standalone" });

        var targetId = GetStringArgument(arguments, "targetId");
        var vaultId = GetStringArgument(arguments, "vaultId");
        var title = GetStringArgument(arguments, "title");
        // `description` is deliberately NOT read: the self-hosted attach route binds
        // AttachFileRequest(Guid FileRecordId) only (FileEndpoints.cs:119), so there is nowhere to
        // put it. Rather than accept it silently, its advertised parameter prose is overlaid at
        // startup to say it has no effect on this edition (SelfHostedToolVisibility, R8-class).
        if (target == "knowledge" && string.IsNullOrWhiteSpace(targetId))
            return JsonSerializer.Serialize(new { error = "targetId is required for target='knowledge'" });
        if (target == "knowledge" && !string.IsNullOrWhiteSpace(vaultId))
            return JsonSerializer.Serialize(new { error = "vaultId is rejected for target='knowledge'; use target='new-knowledge' to create knowledge in a vault" });
        if (target == "knowledge" && !string.IsNullOrWhiteSpace(title))
            return JsonSerializer.Serialize(new { error = "title is rejected for target='knowledge'; the existing knowledge item keeps its title" });
        if (target == "new-knowledge" && string.IsNullOrWhiteSpace(vaultId))
            return JsonSerializer.Serialize(new { error = "vaultId is required for target='new-knowledge'; auto-routing is not available" });
        if (target == "new-knowledge" && !string.IsNullOrWhiteSpace(targetId))
            return JsonSerializer.Serialize(new { error = "targetId is rejected for target='new-knowledge'" });
        if ((target is "inbox" or "standalone") &&
            (!string.IsNullOrWhiteSpace(targetId) || !string.IsNullOrWhiteSpace(vaultId)))
        {
            return JsonSerializer.Serialize(new { error = $"targetId and vaultId are rejected for target='{target}'" });
        }

        var maxInlineBytes = Math.Max(
            1,
            _configuration.GetValue<long?>("Mcp:Upload:MaxInlineBytes") ?? 8_388_608L);
        var encodedUpperBound = EstimateBase64DecodedLength(contentBase64);
        if (encodedUpperBound > maxInlineBytes)
            return InlineUploadSizeError(encodedUpperBound, maxInlineBytes);

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(contentBase64);
        }
        catch (FormatException)
        {
            return JsonSerializer.Serialize(new { error = "contentBase64 is not valid base64" });
        }

        if (bytes.Length == 0)
            return JsonSerializer.Serialize(new { error = "contentBase64 must decode to non-empty file bytes" });
        if (bytes.LongLength > maxInlineBytes)
            return InlineUploadSizeError(bytes.LongLength, maxInlineBytes);

        var contentType = GetStringArgument(arguments, "contentType");
        if (string.IsNullOrWhiteSpace(contentType))
            contentType = InferUploadContentType(fileName);

        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HttpContext available");
        var apiKey = context.Items["ApiKey"] as string
            ?? throw new InvalidOperationException("No API key available for self-hosted mode");
        var baseUrl = (_configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured")).TrimEnd('/');
        var client = _httpClientFactory.CreateClient("McpApiClient");

        if (sandboxVaultId.HasValue && target == "knowledge")
        {
            if (!await VerifyKnowledgeItemInSandboxAsync(client, baseUrl, apiKey, targetId!, sandboxVaultId.Value, cancellationToken, requireAllVaults: true))
                return SandboxViolation("Requested knowledge item is outside the sandboxed vault scope.", sandboxVaultId.Value);
        }

        // MCP_SelfHostedUploadBackend R5-SH: the self-hosted API has exactly ONE upload route —
        // multipart POST /api/v1/files/upload, whose minimal-API handler binds `IFormFile file` BY
        // NAME. The chunked initialize -> streaming -> complete trio this branch used to call has
        // never existed in Knowz.SelfHosted.API, so upload_file 404'd on its first hop from the day
        // it shipped. Do not reintroduce those paths without a SelfHostedRouteManifest entry.
        using var uploadContent = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = ParseContentTypeOrOctetStream(contentType);
        uploadContent.Add(fileContent, "file", fileName);

        using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/files/upload");
        ApplyCommonHeaders(uploadRequest, apiKey, sandboxVaultId);
        uploadRequest.Content = uploadContent;

        using var uploadResponse = await client.SendAsync(uploadRequest, cancellationToken);
        var uploadBody = await uploadResponse.Content.ReadAsStringAsync(cancellationToken);
        // The route answers 201 Created, not 200 — IsSuccessStatusCode covers both.
        if (!uploadResponse.IsSuccessStatusCode)
            return MapApiError(uploadResponse, uploadBody);

        if (!TryReadUploadedFileRecordId(uploadBody, out var uploadedFileRecordId, out var uploadError))
            return JsonSerializer.Serialize(new { error = uploadError });

        var warnings = new List<object>();
        var status = "success";
        var aiProcessing = "not-queued";
        Guid? knowledgeId = null;
        Guid? inboxItemId = null;

        if (target == "standalone")
        {
            warnings.Add(new
            {
                code = "STANDALONE_ORPHAN",
                message = "This file is not attached to any knowledge item. It appears under the Files browser's orphan filter and is not visible to download-restricted users."
            });
        }
        else if (target == "knowledge")
        {
            var attachBody = new Dictionary<string, object?>
            {
                ["fileRecordId"] = uploadedFileRecordId.ToString()
            };
            using var attachRequest = CreateJsonRequest(
                HttpMethod.Post,
                $"{baseUrl}/api/v1/knowledge/{Uri.EscapeDataString(targetId!)}/attachments",
                apiKey,
                attachBody,
                sandboxVaultId);
            using var attachResponse = await client.SendAsync(attachRequest, cancellationToken);
            var attachResponseBody = await attachResponse.Content.ReadAsStringAsync(cancellationToken);
            if (attachResponse.IsSuccessStatusCode)
            {
                knowledgeId = Guid.TryParse(targetId, out var parsedTargetId) ? parsedTargetId : null;
                // FileStorageService.AttachToKnowledgeAsync extracts text inline and then calls
                // IEnrichmentWriter.EnqueueAsync for the parent item (best-effort). Read from the
                // code, not assumed — MCP_SelfHostedUploadBackend R9-SH.
                aiProcessing = "queued";
            }
            else
            {
                status = "partial";
                warnings.Add(new
                {
                    code = "ATTACHMENT_LINK_FAILED",
                    message = $"File {uploadedFileRecordId} was stored, but attaching it returned HTTP {(int)attachResponse.StatusCode}. Retry with attach_files. Details: {attachResponseBody}"
                });
            }
        }
        else
        {
            // R6-SH: 'inbox' and 'new-knowledge' are not expressible on this edition — the upload
            // route takes no createAs/vaultId/title, POST /api/v1/inbox takes a text body and cannot
            // carry a file record, and POST /api/v1/knowledge requires content. The bytes ARE stored,
            // so this is a partial, never a 404 and never a "success".
            status = "partial";
            var alternative = target == "inbox"
                ? "create the inbox item with create_inbox_item, convert it to knowledge, then attach this fileRecordId with attach_files"
                : "create the knowledge item with create_knowledge, then attach this fileRecordId with attach_files";
            warnings.Add(new
            {
                code = "TARGET_NOT_SUPPORTED_SELFHOSTED",
                message = $"target '{target}' is not supported in Knowz Self-Hosted. File {uploadedFileRecordId} was stored; to finish, {alternative} (or call upload_file with target 'knowledge' against an existing item)."
            });
        }

        var response = new Dictionary<string, object?>
        {
            ["status"] = status,
            ["fileRecordId"] = uploadedFileRecordId,
            ["fileName"] = SanitizeUploadFileName(fileName),
            ["fileSize"] = bytes.LongLength,
            ["contentType"] = contentType,
            // Hosted emits mediaType unconditionally (nullable) and warnings only when non-empty
            // (src/Knowz.API/Services/Mcp/McpToolService.cs:8599,8613). An agent must not have to
            // know which backend mode it is talking to, so the SH envelope matches key-for-key.
            // The SH FileUploadResult carries no media classification, hence a null here.
            ["mediaType"] = null,
            ["target"] = target,
            ["knowledgeId"] = knowledgeId,
            ["inboxItemId"] = inboxItemId,
            ["aiProcessing"] = aiProcessing,
            ["message"] = BuildUploadMessage(fileName, bytes.LongLength, target, knowledgeId, inboxItemId, aiProcessing, status)
        };
        if (warnings.Count > 0)
            response["warnings"] = warnings;
        return JsonSerializer.Serialize(response);
    }

    private static System.Net.Http.Headers.MediaTypeHeaderValue ParseContentTypeOrOctetStream(string contentType)
    {
        return System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var parsed) && parsed is not null
            ? parsed
            : new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
    }

    /// <summary>
    /// Reads the self-hosted FileUploadResult, which is returned unwrapped (no { data: ... } envelope).
    /// A body carrying success:false is a failure whatever the status code said.
    /// </summary>
    private static bool TryReadUploadedFileRecordId(string body, out Guid fileRecordId, out string? error)
    {
        fileRecordId = Guid.Empty;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Upload response was not a JSON object";
                return false;
            }

            if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            {
                error = "The self-hosted API reported the upload as unsuccessful";
                return false;
            }

            if (!root.TryGetProperty("fileRecordId", out var id) ||
                !Guid.TryParse(id.ValueKind == JsonValueKind.String ? id.GetString() : id.ToString(), out fileRecordId))
            {
                error = "Upload response was missing fileRecordId";
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            error = "Upload response was not valid JSON";
            return false;
        }
    }

    /// <summary>
    /// MCP_SelfHostedToolContract R10. count_knowledge cannot be a ToolMapping: a mapping can neither
    /// force pageSize=1 nor reshape the response. The old mapping pointed at the UNFILTERED
    /// /knowledge/stats route with QueryParams:null, so every filtered question got a tenant-wide
    /// total — a wrong answer, which is worse than an error.
    /// </summary>
    private async Task<string> ExecuteCountKnowledgeAsync(
        Dictionary<string, object> arguments,
        Guid? sandboxVaultId,
        CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HttpContext available");
        var apiKey = context.Items["ApiKey"] as string
            ?? throw new InvalidOperationException("No API key available for self-hosted mode");
        var baseUrl = (_configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured")).TrimEnd('/');

        (string Argument, string Wire)[] filterMap =
        {
            ("knowledgeType", "type"),
            ("titlePattern", "title"),
            ("fileNamePattern", "fileName"),
            ("startDate", "startDate"),
            ("endDate", "endDate"),
            ("vaultId", "vaultId")
        };

        var queryParts = new List<string> { "pageSize=1" };
        var filters = new Dictionary<string, object?>();
        foreach (var (argument, wire) in filterMap)
        {
            if (!arguments.TryGetValue(argument, out var value) || value is null)
                continue;
            var rendered = value is JsonElement element
                ? element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString()
                : value.ToString();
            if (string.IsNullOrWhiteSpace(rendered))
                continue;
            queryParts.Add($"{HttpUtility.UrlEncode(wire)}={HttpUtility.UrlEncode(rendered)}");
            filters[argument] = rendered;
        }

        var url = $"{baseUrl}/api/v1/knowledge?{string.Join("&", queryParts)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyCommonHeaders(request, apiKey, sandboxVaultId);

        var client = _httpClientFactory.CreateClient("McpApiClient");
        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            return MapApiError(response, body);

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("totalItems", out var totalItems) ||
                !totalItems.TryGetInt64(out var count))
            {
                // Never invent a 0: an unreadable body is an error, not "no matches".
                return JsonSerializer.Serialize(new { error = "The knowledge list response did not contain totalItems" });
            }

            return JsonSerializer.Serialize(new { count, filters });
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { error = "The knowledge list response was not valid JSON" });
        }
    }

    // R12 is inert on self-hosted: a single-call multipart upload has no session to release, so
    // the best-effort DELETE /api/v1/files/upload/{uploadId} cleanup has no counterpart here.

    private void ApplyCommonHeaders(HttpRequestMessage request, string apiKey, Guid? sandboxVaultId)
    {
        request.Headers.Add("X-Api-Key", apiKey);
        if (sandboxVaultId.HasValue)
        {
            request.Headers.TryAddWithoutValidation(
                McpApiProxyService.SandboxVaultIdHeaderName,
                sandboxVaultId.Value.ToString("D"));

            var serviceKey = _configuration["MCP:ServiceKey"];
            if (!string.IsNullOrWhiteSpace(serviceKey))
            {
                request.Headers.TryAddWithoutValidation("X-Service-Key", serviceKey);
            }
        }
    }

    private HttpRequestMessage CreateJsonRequest(
        HttpMethod method,
        string url,
        string apiKey,
        object body,
        Guid? sandboxVaultId = null)
    {
        var request = new HttpRequestMessage(method, url);
        ApplyCommonHeaders(request, apiKey, sandboxVaultId);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    private static string SandboxViolation(string message, Guid pinnedVaultId) =>
        JsonSerializer.Serialize(new
        {
            success = false,
            error = message,
            code = "sandbox_vault_violation",
            sandboxVaultId = pinnedVaultId
        });

    private static bool HasCaseCollidingKeys(Dictionary<string, object> arguments)
    {
        if (arguments.Count <= 1 || arguments.Comparer.Equals(StringComparer.OrdinalIgnoreCase))
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in arguments.Keys)
        {
            if (!seen.Add(key))
                return true;
        }

        return false;
    }

    private (Guid? SandboxVaultId, Dictionary<string, object> Arguments, string? ErrorJson) ValidateAndPrepareSandbox(
        string toolName,
        Dictionary<string, object> arguments)
    {
        var rawSandbox = _httpContextAccessor.HttpContext?.GetSandboxVaultId();
        if (string.IsNullOrWhiteSpace(rawSandbox))
            return (null, arguments, null);

        if (!Guid.TryParse(rawSandbox.Trim(), out var sandboxVaultId) || sandboxVaultId == Guid.Empty)
        {
            return (null, arguments, SandboxViolation("Invalid sandboxed vault scope.", Guid.Empty));
        }

        if (HasCaseCollidingKeys(arguments))
        {
            return (sandboxVaultId, arguments, SandboxViolation(
                "Duplicate arguments differing only by case are not permitted on a vault-sandboxed MCP connection.",
                sandboxVaultId));
        }

        var normalized = new Dictionary<string, object>(arguments.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in arguments)
        {
            normalized[kvp.Key] = kvp.Value;
        }

        foreach (var key in new[] { "vaultId", "parentVaultId", "targetVaultId", "destinationVaultId" })
        {
            var rawVal = GetStringArgument(normalized, key);
            if (string.IsNullOrWhiteSpace(rawVal))
                continue;

            if (!Guid.TryParse(rawVal.Trim(), out var parsed) || parsed == Guid.Empty || parsed != sandboxVaultId)
            {
                return (sandboxVaultId, normalized, SandboxViolation(
                    $"Argument '{key}' ('{rawVal}') is outside the sandboxed vault scope ({sandboxVaultId:D}).",
                    sandboxVaultId));
            }
        }

        if (toolName == "create_inbox_item")
        {
            return (sandboxVaultId, normalized, SandboxViolation(
                "create_inbox_item is not permitted on a vault-sandboxed MCP connection.",
                sandboxVaultId));
        }

        if (toolName == "create_vault")
        {
            var parentRaw = GetStringArgument(normalized, "parentVaultId");
            if (string.IsNullOrWhiteSpace(parentRaw))
            {
                return (sandboxVaultId, normalized, SandboxViolation(
                    $"create_vault requires parentVaultId matching the sandboxed vault ({sandboxVaultId:D}).",
                    sandboxVaultId));
            }
        }

        if (toolName == "upload_file")
        {
            var target = GetStringArgument(normalized, "target")?.Trim().ToLowerInvariant();
            if (target is "inbox" or "standalone")
            {
                return (sandboxVaultId, normalized, SandboxViolation(
                    $"upload_file target '{target}' is not permitted on a vault-sandboxed MCP connection.",
                    sandboxVaultId));
            }

            if (target == "new-knowledge")
            {
                normalized["vaultId"] = sandboxVaultId.ToString("D");
            }
        }

        if (toolName == "attach_files")
        {
            var targetType = GetStringArgument(normalized, "targetType")?.Trim();
            if (string.Equals(targetType, "inbox", StringComparison.OrdinalIgnoreCase))
            {
                return (sandboxVaultId, normalized, SandboxViolation(
                    "Attaching files to inbox is not permitted on a vault-sandboxed MCP connection.",
                    sandboxVaultId));
            }
        }

        var sandboxStr = sandboxVaultId.ToString("D");
        if (toolName is "search_knowledge" or "advanced_search" or "list_knowledge_items"
            or "create_knowledge" or "list_topics" or "get_topic_details" or "get_statistics"
            or "count_knowledge" or "search_by_file_pattern" or "search_by_title_pattern"
            or "ask_question" or "list_vault_contents" or "find_entities")
        {
            normalized["vaultId"] = sandboxStr;
        }

        if (toolName is "search_knowledge" or "advanced_search" or "list_vault_contents")
        {
            normalized["includeChildVaults"] = false;
        }

        if (toolName == "ask_question")
        {
            normalized["includeDescendants"] = false;
        }

        if (toolName is "search_knowledge" or "advanced_search" or "list_vaults" or "ask_question")
        {
            normalized["includeSharedVaults"] = false;
        }

        return (sandboxVaultId, normalized, null);
    }

    private static bool TryGetPreflightKnowledgeItemId(
        string toolName,
        Dictionary<string, object> arguments,
        out string? itemId,
        out bool requireAllVaults)
    {
        var (paramName, isWrite) = toolName switch
        {
            "update_knowledge" => ("id", true),
            "amend_knowledge" => ("id", true),
            "add_comment" => ("knowledgeItemId", true),
            "list_comments" => ("knowledgeItemId", false),
            "get_version_history" => ("knowledgeId", false),
            _ => ((string?)null, false)
        };

        if (paramName is null)
        {
            itemId = null;
            requireAllVaults = false;
            return false;
        }

        itemId = GetStringArgument(arguments, paramName);
        requireAllVaults = isWrite;
        return true;
    }

    private async Task<bool> VerifyKnowledgeItemInSandboxAsync(
        HttpClient client,
        string baseUrl,
        string apiKey,
        string itemId,
        Guid sandboxVaultId,
        CancellationToken cancellationToken,
        bool requireAllVaults = false)
    {
        using var verifyRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl}/api/v1/knowledge/{Uri.EscapeDataString(itemId)}");
        ApplyCommonHeaders(verifyRequest, apiKey, sandboxVaultId);

        try
        {
            using var response = await client.SendAsync(verifyRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return false;

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return TrySanitizeKnowledgeItemForSandbox(body, sandboxVaultId, out _, requireAllVaults);
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> VerifyFileRecordInSandboxAsync(
        HttpClient client,
        string baseUrl,
        string apiKey,
        string fileRecordId,
        Guid sandboxVaultId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileRecordId) || !Guid.TryParse(fileRecordId.Trim(), out var parsedId) || parsedId == Guid.Empty)
            return false;

        using var verifyRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"{baseUrl}/api/v1/files/{Uri.EscapeDataString(parsedId.ToString("D"))}");
        ApplyCommonHeaders(verifyRequest, apiKey, sandboxVaultId);

        try
        {
            using var response = await client.SendAsync(verifyRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return false;

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
                return false;

            var node = JsonNode.Parse(body);
            if (node is not JsonObject obj)
                return false;

            if (TryGetPropertyCaseInsensitive(obj, "vaultId", out _, out var vaultNode) && vaultNode is not null)
            {
                return TryReadGuidProperty(obj, "vaultId", out var fileVaultId) && fileVaultId == sandboxVaultId;
            }

            // No vaultId is permitted ONLY for an unattached caller upload (no knowledgeId and no foreign vault links);
            // GET /api/v1/files/{id} has already verified caller staging custody via OrdinaryFileScope.
            if (TryGetPropertyCaseInsensitive(obj, "knowledgeId", out _, out var knowledgeNode) && knowledgeNode is not null)
                return false;

            if (TryGetPropertyCaseInsensitive(obj, "vaults", out _, out var vaultsNode) && vaultsNode is JsonArray vaultsArray && vaultsArray.Count > 0)
            {
                return vaultsArray.All(entry => entry is JsonObject vObj && TryReadGuidProperty(vObj, "id", out var vid) && vid == sandboxVaultId);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TrySanitizeKnowledgeItemForSandbox(
        string responseBody,
        Guid sandboxVaultId,
        out string sanitizedJson,
        bool requireAllVaults = false)
    {
        sanitizedJson = string.Empty;
        if (string.IsNullOrWhiteSpace(responseBody))
            return false;

        try
        {
            var node = JsonNode.Parse(responseBody);
            if (node is not JsonObject obj)
                return false;

            if (!IsJsonObjectInSandboxVault(obj, sandboxVaultId, requireAllVaults))
                return false;

            // Strip any foreign vault entries from multi-vault projections before returning.
            if (TryGetPropertyCaseInsensitive(obj, "vaults", out var vaultsKey, out var vaultsNode)
                && vaultsNode is JsonArray vaultsArray)
            {
                var filtered = new JsonArray();
                foreach (var entry in vaultsArray)
                {
                    if (entry is JsonObject vObj && TryReadGuidProperty(vObj, "id", out var vid) && vid == sandboxVaultId)
                    {
                        filtered.Add(vObj.DeepClone());
                    }
                }
                obj[vaultsKey!] = filtered;
            }

            sanitizedJson = obj.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsJsonObjectInSandboxVault(JsonObject obj, Guid sandboxVaultId, bool requireAllVaults = false)
    {
        if (TryGetPropertyCaseInsensitive(obj, "vaults", out _, out var vaultsNode) && vaultsNode is JsonArray vaultsArray)
        {
            if (vaultsArray.Count == 0)
                return false;

            if (requireAllVaults)
            {
                return vaultsArray.All(entry =>
                    entry is JsonObject vObj && TryReadGuidProperty(vObj, "id", out var vid) && vid == sandboxVaultId);
            }

            foreach (var entry in vaultsArray)
            {
                if (entry is JsonObject vObj && TryReadGuidProperty(vObj, "id", out var vid) && vid == sandboxVaultId)
                    return true;
            }
            return false;
        }

        if (TryReadGuidProperty(obj, "vaultId", out var directVaultId))
            return directVaultId == sandboxVaultId;

        if (TryGetPropertyCaseInsensitive(obj, "vault", out _, out var vaultNode)
            && vaultNode is JsonObject vaultObj
            && TryReadGuidProperty(vaultObj, "id", out var nestedVaultId))
        {
            return nestedVaultId == sandboxVaultId;
        }

        // Fail closed when item carries no verifiable vault membership.
        return false;
    }

    private static string FilterListVaultsResponseForSandbox(string responseBody, Guid sandboxVaultId)
    {
        try
        {
            var node = JsonNode.Parse(responseBody);
            if (node is JsonObject obj && TryGetPropertyCaseInsensitive(obj, "vaults", out var vaultsKey, out var vaultsNode) && vaultsNode is JsonArray arr)
            {
                obj[vaultsKey!] = FilterVaultArray(arr, sandboxVaultId);
                return obj.ToJsonString();
            }

            if (node is JsonArray rawArr)
            {
                return FilterVaultArray(rawArr, sandboxVaultId).ToJsonString();
            }
        }
        catch (JsonException)
        {
            // Fall through to fail-closed empty list.
        }

        return JsonSerializer.Serialize(new { vaults = Array.Empty<object>() });
    }

    private static JsonArray FilterVaultArray(JsonArray arr, Guid sandboxVaultId)
    {
        var filtered = new JsonArray();
        foreach (var entry in arr)
        {
            if (entry is not JsonObject vObj || !TryReadGuidProperty(vObj, "id", out var vid) || vid != sandboxVaultId)
                continue;

            var clone = (JsonObject)vObj.DeepClone();
            if (TryGetPropertyCaseInsensitive(clone, "parentVaultId", out var parentKey, out _))
                clone[parentKey!] = null;
            if (TryGetPropertyCaseInsensitive(clone, "parentVaultName", out var parentNameKey, out _))
                clone[parentNameKey!] = null;
            if (TryGetPropertyCaseInsensitive(clone, "hasChildren", out var hasChildrenKey, out _))
                clone[hasChildrenKey!] = false;
            filtered.Add(clone);
        }

        return filtered;
    }

    private static string FilterTopicDetailsResponseForSandbox(string responseBody, Guid sandboxVaultId)
    {
        try
        {
            var node = JsonNode.Parse(responseBody);
            if (node is not JsonObject obj)
                return SandboxViolation("Requested topic is outside the sandboxed vault scope.", sandboxVaultId);

            var hasTopicVaultId = TryReadGuidProperty(obj, "vaultId", out var topicVaultId);
            if (hasTopicVaultId && topicVaultId != sandboxVaultId)
                return SandboxViolation("Requested topic is outside the sandboxed vault scope.", sandboxVaultId);

            string? itemsKey = null;
            JsonArray? itemsArr = null;
            if (TryGetPropertyCaseInsensitive(obj, "knowledgeItems", out var kiKey, out var kiNode) && kiNode is JsonArray kiArr)
            {
                itemsKey = kiKey;
                itemsArr = kiArr;
            }
            else if (TryGetPropertyCaseInsensitive(obj, "items", out var itKey, out var itNode) && itNode is JsonArray itArr)
            {
                itemsKey = itKey;
                itemsArr = itArr;
            }

            if (itemsArr is null || itemsKey is null)
            {
                return hasTopicVaultId
                    ? obj.ToJsonString()
                    : SandboxViolation("Requested topic is outside the sandboxed vault scope.", sandboxVaultId);
            }

            var filtered = new JsonArray();
            foreach (var entry in itemsArr)
            {
                if (entry is JsonObject itemObj && IsJsonObjectInSandboxVault(itemObj, sandboxVaultId))
                    filtered.Add(itemObj.DeepClone());
            }

            if ((itemsArr.Count > 0 && filtered.Count == 0) || (filtered.Count == 0 && !hasTopicVaultId))
                return SandboxViolation("Requested topic is outside the sandboxed vault scope.", sandboxVaultId);

            obj[itemsKey] = filtered;
            return obj.ToJsonString();
        }
        catch (JsonException)
        {
            return SandboxViolation("Requested topic is outside the sandboxed vault scope.", sandboxVaultId);
        }
    }

    private static bool TryGetPropertyCaseInsensitive(
        JsonObject obj,
        string name,
        out string? matchedKey,
        out JsonNode? value)
    {
        foreach (var kvp in obj)
        {
            if (string.Equals(kvp.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                matchedKey = kvp.Key;
                value = kvp.Value;
                return true;
            }
        }

        matchedKey = null;
        value = null;
        return false;
    }

    private static bool TryReadGuidProperty(JsonObject obj, string name, out Guid parsed)
    {
        parsed = Guid.Empty;
        if (!TryGetPropertyCaseInsensitive(obj, name, out _, out var node) || node is null)
            return false;

        var raw = node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString().Trim('"');
        return Guid.TryParse(raw, out parsed) && parsed != Guid.Empty;
    }

    private static string? GetStringArgument(Dictionary<string, object> arguments, string name)
    {
        if (!arguments.TryGetValue(name, out var value) || value is null)
            return null;
        return value is JsonElement element
            ? element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString()
            : value.ToString();
    }

    private static string MapApiError(HttpResponseMessage response, string body)
    {
        var retryAfterSeconds = response.Headers.RetryAfter?.Delta?.TotalSeconds is double delta
            ? (int)Math.Ceiling(delta)
            : response.Headers.TryGetValues("Retry-After", out var values) && int.TryParse(values.FirstOrDefault(), out var parsed)
                ? parsed
                : (int?)null;
        return JsonSerializer.Serialize(new
        {
            error = $"API returned {(int)response.StatusCode}",
            status = (int)response.StatusCode,
            retryAfterSeconds,
            details = body
        });
    }

    private static string InlineUploadSizeError(long actualBytes, long limitBytes) =>
        JsonSerializer.Serialize(new
        {
            error = $"File is {FormatUploadBytes(actualBytes)}; the inline MCP upload limit is {FormatUploadBytes(limitBytes)}. " +
                "Upload larger files through the web UI or POST them directly to " +
                "/api/v1/files/upload (multipart, 500 MB ceiling), then link the returned fileRecordId with attach_files."
        });

    private static string InferUploadContentType(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".md" => "text/markdown",
            ".json" => "application/json",
            ".csv" => "text/csv",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".m4a" => "audio/mp4",
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".zip" => "application/zip",
            _ => "application/octet-stream"
        };

    private static long EstimateBase64DecodedLength(string value)
    {
        long characterCount = 0;
        char previous = '\0';
        char last = '\0';
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
                continue;
            characterCount++;
            previous = last;
            last = character;
        }

        var padding = last == '=' ? previous == '=' ? 2 : 1 : 0;
        return Math.Max(0, ((characterCount + 3L) / 4L * 3L) - padding);
    }

    private static string SanitizeUploadFileName(string fileName) => fileName
        .Replace("<", string.Empty, StringComparison.Ordinal)
        .Replace(">", string.Empty, StringComparison.Ordinal)
        .Replace("{{", string.Empty, StringComparison.Ordinal)
        .Replace("}}", string.Empty, StringComparison.Ordinal)
        .Replace("###", string.Empty, StringComparison.Ordinal);

    private static string BuildUploadMessage(
        string fileName,
        long fileSize,
        string target,
        Guid? knowledgeId,
        Guid? inboxItemId,
        string aiProcessing,
        string status)
    {
        var destination = target switch
        {
            "knowledge" when knowledgeId.HasValue => $" and attached it to knowledge item {knowledgeId}",
            "knowledge" => " but could not attach it to the knowledge item",
            "new-knowledge" or "inbox" => $" but this edition cannot create a '{target}' item from an upload",
            _ => " as a standalone orphan file"
        };
        var processing = aiProcessing == "queued"
            ? " AI processing queued."
            : " AI processing was not queued.";
        return $"Uploaded {SanitizeUploadFileName(fileName)} ({FormatUploadBytes(fileSize)}){destination}.{processing}";
    }

    private static string FormatUploadBytes(long bytes)
    {
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024d * 1024d):0.#} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:0.#} KB";
        return $"{bytes} bytes";
    }

    private async Task<string> ExecuteAttachFilesAsync(
        Dictionary<string, object> arguments,
        Guid? sandboxVaultId,
        CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HttpContext available");
        var apiKey = context.Items["ApiKey"] as string
            ?? throw new InvalidOperationException("No API key available for self-hosted mode");
        var baseUrl = (_configuration["Knowz:BaseUrl"]
            ?? throw new InvalidOperationException("Knowz:BaseUrl is not configured")).TrimEnd('/');

        if (!arguments.TryGetValue("targetId", out var targetIdObj) || targetIdObj == null)
            return JsonSerializer.Serialize(new { error = "targetId parameter is required" });

        if (!arguments.TryGetValue("targetType", out var targetTypeObj) || targetTypeObj == null)
            return JsonSerializer.Serialize(new { error = "targetType parameter is required" });

        var targetId = targetIdObj is JsonElement teId ? teId.GetString() : targetIdObj.ToString();
        var targetType = targetTypeObj is JsonElement teTy ? teTy.GetString() : targetTypeObj.ToString();

        if (targetType != "knowledge")
            return JsonSerializer.Serialize(new { error = $"targetType '{targetType}' is not supported. Only 'knowledge' is supported." });

        if (!arguments.TryGetValue("fileRecordIds", out var idsObj) || idsObj == null)
            return JsonSerializer.Serialize(new { error = "fileRecordIds parameter is required" });

        var fileRecordIds = new List<string>();
        if (idsObj is JsonElement je && je.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in je.EnumerateArray())
                fileRecordIds.Add(item.GetString() ?? item.ToString());
        }
        else if (idsObj is IEnumerable<object> enumerable)
        {
            fileRecordIds.AddRange(enumerable.Select(o => o.ToString()!));
        }
        else
        {
            fileRecordIds.Add(idsObj.ToString()!);
        }

        if (fileRecordIds.Count > 100)
            fileRecordIds = fileRecordIds.Take(100).ToList();

        var client = _httpClientFactory.CreateClient("McpApiClient");
        if (sandboxVaultId.HasValue)
        {
            if (string.IsNullOrWhiteSpace(targetId)
                || !await VerifyKnowledgeItemInSandboxAsync(client, baseUrl, apiKey, targetId, sandboxVaultId.Value, cancellationToken, requireAllVaults: true))
            {
                return SandboxViolation(
                    "Requested knowledge item is outside the sandboxed vault scope.",
                    sandboxVaultId.Value);
            }

            foreach (var fileRecordId in fileRecordIds)
            {
                if (!await VerifyFileRecordInSandboxAsync(client, baseUrl, apiKey, fileRecordId, sandboxVaultId.Value, cancellationToken))
                {
                    return SandboxViolation(
                        "One or more requested files are outside the sandboxed vault scope.",
                        sandboxVaultId.Value);
                }
            }
        }

        var results = new List<object>();
        var errors = new List<object>();
        var attachedCount = 0;

        foreach (var fileRecordId in fileRecordIds)
        {
            var url = $"{baseUrl}/api/v1/knowledge/{Uri.EscapeDataString(targetId!)}/attachments";
            var body = JsonSerializer.Serialize(new { fileRecordId });

            var request = new HttpRequestMessage(HttpMethod.Post, url);
            ApplyCommonHeaders(request, apiKey, sandboxVaultId);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            try
            {
                var response = await client.SendAsync(request, cancellationToken);
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    attachedCount++;
                    results.Add(new { fileRecordId, status = "attached" });
                }
                else
                {
                    errors.Add(new { fileRecordId, error = $"HTTP {(int)response.StatusCode}", details = responseBody });
                }
            }
            catch (Exception ex)
            {
                errors.Add(new { fileRecordId, error = ex.Message });
            }
        }

        return JsonSerializer.Serialize(new
        {
            status = errors.Count == 0 ? "success" : "partial",
            targetType,
            targetId,
            attachedCount,
            results,
            errors
        });
    }
}

internal record ToolMapping(
    HttpMethod Method,
    string PathTemplate,
    string[]? PathParams,
    string[]? QueryParams,
    Dictionary<string, string>? ArgRenames,
    string[]? BodyParams = null);
