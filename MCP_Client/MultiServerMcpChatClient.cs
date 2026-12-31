using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MCP_Client;

public class ToolDefinitionModel
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public JsonElement JsonSchema { get; set; }
}

public class ResourceDefinitionModel
{
    public string Name { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Uri { get; set; } = string.Empty;
    public string MimeType { get; set; } = string.Empty;
    public McpClient Client { get; set; } = null!;
}

public class PromptDefinitionModel
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<PromptArgument> Arguments { get; set; } = new();
    public McpClient Client { get; set; } = null!;
}

public class MultiServerMcpChatClient : IAsyncDisposable
{
    private readonly LlmRestClient _llmClient;
    private readonly List<IAsyncDisposable> _asyncDisposables = new();
    private readonly Dictionary<string, McpClient> _toolToClient = new();
    private readonly List<ToolDefinitionModel> _availableTools = new();
    private readonly List<ResourceDefinitionModel> _availableResources = new();
    private readonly List<PromptDefinitionModel> _availablePrompts = new();
    private readonly Dictionary<string, McpClient> _resourceToClient = new(); // key: resource URI

    /// <summary>
    /// Creates a multi-server MCP chat client connected to an LLM.
    /// </summary>
    public MultiServerMcpChatClient(string llmApiKey, string model = "gemini-3.5-flash-lite")
    {
        _llmClient = new LlmRestClient(llmApiKey, model);
    }

    /// <summary>
    /// Reads server_config.json, launches each configured MCP server subprocess,
    /// connects via stdio, and aggregates their tools.
    /// </summary>
    public async Task ConnectToServersAsync(string configPath = "server_config.json")
    {
        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException($"Server configuration file not found at {configPath}");
        }

        string jsonContent = await File.ReadAllTextAsync(configPath);
        using var doc = JsonDocument.Parse(jsonContent);

        if (!doc.RootElement.TryGetProperty("mcpServers", out var serversProp))
        {
            throw new InvalidOperationException("Config file missing 'mcpServers' object.");
        }

        foreach (var serverProperty in serversProp.EnumerateObject())
        {
            string serverName = serverProperty.Name;
            var serverConfig = serverProperty.Value;

            string command = serverConfig.GetProperty("command").GetString() ?? throw new InvalidOperationException($"Server {serverName} missing command.");

            var argsList = new List<string>();
            if (serverConfig.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var arg in argsProp.EnumerateArray())
                {
                    if (arg.GetString() is string s) argsList.Add(s);
                }
            }

            try
            {
                var transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Command = command,
                    Arguments = argsList.ToArray()
                });

                var mcpClient = await McpClient.CreateAsync(transport);
                _asyncDisposables.Add(mcpClient);

                // Discover tools
                var toolsResponse = await mcpClient.ListToolsAsync();
                var tools = toolsResponse.ToList();

                // Discover resources
                var resourcesResponse = await mcpClient.ListResourcesAsync();
                var resources = resourcesResponse.ToList();

                // Discover resource templates
                var templatesResponse = await mcpClient.ListResourceTemplatesAsync();
                var templates = templatesResponse.ToList();

                // Discover prompts (optional - some servers don't support it)
                List<McpClientPrompt> prompts = new();
                try
                {
                    var promptsResponse = await mcpClient.ListPromptsAsync();
                    prompts = promptsResponse.ToList();
                }
                catch (Exception ex) when (ex.Message.Contains("Method not found") || ex.Message.Contains("not supported"))
                {
                    Console.Error.WriteLine($"[trace] Server '{serverName}' does not support prompts: {ex.Message}");
                }

                Console.Error.WriteLine($"[trace] Connected to {serverName} with tools: {string.Join(", ", tools.Select(t => t.Name))}, resources: {resources.Count}, prompts: {prompts.Count}");

                foreach (var tool in tools)
                {
                    _toolToClient[tool.Name] = mcpClient;
                    _availableTools.Add(new ToolDefinitionModel
                    {
                        Name = tool.Name,
                        Description = tool.Description,
                        JsonSchema = tool.JsonSchema
                    });
                }

                foreach (var res in resources)
                {
                    _resourceToClient[res.Uri] = mcpClient;
                    _availableResources.Add(new ResourceDefinitionModel
                    {
                        Name = res.Name,
                        Title = res.Title,
                        Uri = res.Uri,
                        MimeType = res.MimeType,
                        Client = mcpClient
                    });
                }

                foreach (var tmpl in templates)
                {
                    _resourceToClient[tmpl.UriTemplate] = mcpClient;
                    _availableResources.Add(new ResourceDefinitionModel
                    {
                        Name = tmpl.Name,
                        Title = tmpl.Title,
                        Uri = tmpl.UriTemplate,
                        MimeType = tmpl.MimeType,
                        Client = mcpClient
                    });
                }

                foreach (var prompt in prompts)
                {
                    _availablePrompts.Add(new PromptDefinitionModel
                    {
                        Name = prompt.Name,
                        Description = prompt.Description,
                        Arguments = new List<PromptArgument>(), // McpClientPrompt may not have Arguments property
                        Client = mcpClient
                    });
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[trace] Failed to connect to server '{serverName}': {ex.Message}");
            }
        }

        Console.WriteLine($"\nConnected to all servers. Total available tools: {_availableTools.Count}");
    }

    /// <summary>
    /// Keys that LLM's functionDeclarations.parameters does not accept,
    /// even though they are valid in JSON Schema. Reference MCP servers
    /// frequently ship them inside tool input schemas.
    /// </summary>
    private static readonly HashSet<string> _unsupportedSchemaKeys = new()
    {
        "$schema", "additionalProperties", "exclusiveMinimum", "exclusiveMaximum",
        "if", "then", "else", "dependentRequired", "dependentSchemas",
        "patternProperties", "maxItems", "minItems"
    };

    /// <summary>
    /// Recursively removes JSON-Schema keywords that LLM API rejections
    /// (e.g. $schema, additionalProperties, x-* extensions) from a tool parameter
    /// schema, so the schema can be sent as a function declaration.
    /// </summary>
    private static JsonNode? SanitizeSchemaForLlm(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var cleaned = new JsonObject();
                foreach (var kvp in obj)
                {
                    string key = kvp.Key;
                    if (_unsupportedSchemaKeys.Contains(key) || key.StartsWith("x-")) continue;
                    // DeepClone so the child has no parent and can be re-parented
                    cleaned[key] = SanitizeSchemaForLlm(kvp.Value?.DeepClone());
                }
                return cleaned;
            case JsonArray arr:
                var cleanArr = new JsonArray();
                foreach (var item in arr)
                {
                    cleanArr.Add(SanitizeSchemaForLlm(item.DeepClone()));
                }
                return cleanArr;
            default:
                // Leaf value (string, number, bool, null): use as-is
                return node;
        }
    }

    /// <summary>
    /// Sends user query to the LLM, handles multi-turn tool calling across different
    /// MCP servers, and prints the response.
    /// </summary>
    public async Task ProcessQueryAsync(string query)
    {
        var messages = new List<Dictionary<string, object>>
        {
            new() { ["role"] = "user", ["parts"] = new[] { new { text = query } } }
        };

        bool continueQuery = true;
        while (continueQuery)
        {
            var functionDeclarations = _availableTools.Select(t =>
            {
                string rawSchema = t.JsonSchema.ValueKind == JsonValueKind.Undefined ? "{}" : t.JsonSchema.GetRawText();
                var schemaNode = JsonNode.Parse(rawSchema);
                return new FunctionDeclaration
                {
                    Name = t.Name,
                    Description = t.Description,
                    Parameters = SanitizeSchemaForLlm(schemaNode)
                };
            }).ToList();

            var responseJson = await _llmClient.GenerateContentAsync(messages, functionDeclarations);
            var response = JsonDocument.Parse(responseJson);

            var candidates = response.RootElement.GetProperty("candidates");
            if (candidates.GetArrayLength() == 0)
            {
                Console.WriteLine("No response from model");
                break;
            }

            var candidate = candidates[0];
            var content = candidate.GetProperty("content");
            var parts = content.GetProperty("parts").EnumerateArray().ToList();

            var functionCalls = parts.Where(p => p.TryGetProperty("functionCall", out _)).ToList();
            var textParts = parts.Where(p => p.TryGetProperty("text", out _)).ToList();

            foreach (var part in textParts)
            {
                Console.WriteLine(part.GetProperty("text").GetString());
            }

            if (!functionCalls.Any())
            {
                continueQuery = false;
                continue;
            }

            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "model",
                ["parts"] = parts.Select(p => p.Clone()).ToArray()
            });

            var functionResponses = new List<object>();
            foreach (var fc in functionCalls)
            {
                var functionCall = fc.GetProperty("functionCall");
                var toolName = functionCall.GetProperty("name").GetString() ?? "";
                var args = functionCall.GetProperty("args");

                var argsDict = args.EnumerateObject().ToDictionary(
                    kvp => kvp.Name,
                    kvp => kvp.Value);

                Console.WriteLine($"Calling tool {toolName} with args {JsonSerializer.Serialize(argsDict)}");

                try
                {
                    if (!_toolToClient.TryGetValue(toolName, out var targetClient))
                    {
                        throw new InvalidOperationException($"No server found that provides tool '{toolName}'.");
                    }

                    var mcpArgs = new Dictionary<string, object?>();
                    foreach (var kvp in argsDict)
                    {
                        mcpArgs[kvp.Key] = JsonSerializer.Deserialize<object>(kvp.Value.GetRawText());
                    }

                    var result = await targetClient.CallToolAsync(toolName, mcpArgs);
                    var resultText = result.Content?.FirstOrDefault(c => c is TextContentBlock) is TextContentBlock textBlock
                        ? textBlock.Text
                        : "No result";

                    functionResponses.Add(new
                    {
                        functionResponse = new
                        {
                            name = toolName,
                            response = new { result = resultText }
                        }
                    });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error calling tool {toolName}: {ex.Message}");
                    functionResponses.Add(new
                    {
                        functionResponse = new
                        {
                            name = toolName,
                            response = new { error = ex.Message }
                        }
                    });
                }
            }

            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "user",
                ["parts"] = functionResponses.ToArray()
            });
        }
    }

    /// <summary>
    /// Runs the interactive chat loop.
    /// </summary>
    public async Task ChatLoopAsync()
    {
        Console.WriteLine();
        PrintHelp();

        while (true)
        {
            try
            {
                Console.Write("\nQuery: ");
                string? query = Console.ReadLine()?.Trim();

                if (string.IsNullOrEmpty(query)) continue;
                if (query.Equals("quit", StringComparison.OrdinalIgnoreCase)) break;

                // Help command: /help or /?
                if (query.Equals("/help", StringComparison.OrdinalIgnoreCase) || query.Equals("/?", StringComparison.OrdinalIgnoreCase))
                {
                    PrintHelp();
                    continue;
                }

                // Resource command: @<name> or @<uri>
                if (query.StartsWith("@", StringComparison.OrdinalIgnoreCase))
                {
                    var resourceName = query[1..].Trim();
                    Console.WriteLine(await ReadResourceAsync(resourceName));
                    continue;
                }

                // Prompt list command: /prompts (exact match first)
                if (query.Equals("/prompts", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(ListPrompts());
                    continue;
                }

                // Prompt command: /prompt <name> <arg=value>...
                if (query.StartsWith("/prompt ", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = query[8..].Trim();
                    var spaceIdx = rest.IndexOf(' ');
                    var promptName = spaceIdx < 0 ? rest : rest[..spaceIdx];
                    var argStr = spaceIdx < 0 ? "" : rest[(spaceIdx + 1)..];
                    var args = ParsePromptArgs(argStr);
                    var promptText = await ExecutePromptAsync(promptName, args);
                    Console.WriteLine(promptText);
                    // Feed the prompt into the LLM conversation
                    await ProcessQueryAsync(promptText);
                    continue;
                }

                // Resource list command: /resources
                if (query.Equals("/resources", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(ListResources());
                    continue;
                }

                await ProcessQueryAsync(query);
                Console.WriteLine();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\nError: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Gracefully cleans up and disposes all MCP clients and transports in reverse order.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _llmClient.Dispose();
        // Dispose in reverse order (LIFO) to avoid resource leaks.
        // Disposing an McpClient tears down its stdio transport and subprocess.
        for (int i = _asyncDisposables.Count - 1; i >= 0; i--)
        {
            try
            {
                await _asyncDisposables[i].DisposeAsync();
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    /// <summary>
    /// Parses "a=1 b=2 c=3" into a dictionary for prompt arguments.
    /// </summary>
    private static Dictionary<string, string> ParsePromptArgs(string argStr)
    {
        var result = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(argStr)) return result;
        foreach (var token in argStr.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = token.IndexOf('=');
            if (eq > 0)
            {
                result[token[..eq]] = token[(eq + 1)..];
            }
        }
        return result;
    }

    /// <summary>
    /// Reads a resource by URI (supports both static URIs and template URIs).
    /// </summary>
    public async Task<string> ReadResourceAsync(string uri)
    {
        // Resolve "@folders" style shorthand to "papers://folders"
        var resolvedUri = uri;
        var resource = _availableResources.FirstOrDefault(r =>
            r.Name.Equals(uri, StringComparison.OrdinalIgnoreCase) ||
            r.Uri.Equals(uri, StringComparison.OrdinalIgnoreCase));
        if (resource != null)
        {
            resolvedUri = resource.Uri;
        }
        else if (!uri.Contains("://") && _availableResources.Count > 0)
        {
            // Treat as dynamic template: e.g. "@llm_reasoning" → "papers://llm_reasoning"
            foreach (var r in _availableResources.Where(r => r.Uri.Contains("{")))
            {
                resolvedUri = r.Uri[..r.Uri.IndexOf('{')] + uri;
                break;
            }
        }

        if (!_resourceToClient.TryGetValue(resolvedUri, out var client))
        {
            foreach (var kvp in _resourceToClient)
            {
                if (kvp.Key.Contains("{") && MatchUriTemplate(kvp.Key, resolvedUri))
                {
                    client = kvp.Value;
                    break;
                }
            }
        }
        if (client == null)
        {
            return $"# Error: No server provides resource '{resolvedUri}'\n\nAvailable resources:\n" +
                   string.Join("\n", _availableResources.Select(r => $"- {r.Uri}"));
        }

        try
        {
            var result = await client.ReadResourceAsync(resolvedUri);
            var content = result.Contents.FirstOrDefault();
            if (content is TextResourceContents textContent)
                return textContent.Text;
            if (content is BlobResourceContents blobContent)
                return $"[Binary content: {blobContent.Blob.Length} bytes, MIME: {blobContent.MimeType}]";
            return "[No content]";
        }
        catch (Exception ex)
        {
            return $"# Error reading resource '{uri}': {ex.Message}";
        }
    }

    /// <summary>
    /// Simple template matching: "papers://{topic}" matches "papers://llm_reasoning"
    /// </summary>
    private static bool MatchUriTemplate(string template, string uri)
    {
        int brace = template.IndexOf('{');
        if (brace < 0) return template == uri;
        string prefix = template[..brace];
        return uri.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Executes a prompt by name with arguments, returns the generated prompt text.
    /// </summary>
    public async Task<string> ExecutePromptAsync(string name, Dictionary<string, string> args)
    {
        var prompt = _availablePrompts.FirstOrDefault(p => p.Name == name);
        if (prompt == null)
        {
            return $"# Error: Prompt '{name}' not found\n\nAvailable prompts:\n" +
                   string.Join("\n", _availablePrompts.Select(p => $"- {p.Name}"));
        }

        try
        {
            var argObjects = args.ToDictionary(
                kv => kv.Key,
                kv => (object?)kv.Value);
            var result = await prompt.Client.GetPromptAsync(name, argObjects);
            var parts = result.Messages.Select(m =>
            {
                if (m.Content is TextContentBlock t) return t.Text;
                return "[non-text content]";
            });
            return string.Join("\n\n", parts);
        }
        catch (Exception ex)
        {
            return $"# Error executing prompt '{name}': {ex.Message}";
        }
    }

    /// <summary>
    /// Prints the help message with available commands.
    /// </summary>
    private void PrintHelp()
    {
        Console.WriteLine("\nMulti-Server MCP Chatbot Started with LLM!");
        Console.WriteLine("Commands:");
        Console.WriteLine("  @folders            - list available topic resources");
        Console.WriteLine("  @<topic>            - read papers for a topic resource (e.g. @papers://folders)");
        Console.WriteLine("  /prompts            - list available prompts");
        Console.WriteLine("  /prompt <name> <arg=value>... - execute a prompt (e.g. /prompt prompt_research_paper topic=llm numPapers=3)");
        Console.WriteLine("  /resources          - list all available resources");
        Console.WriteLine("  /help, /?           - show this help message");
        Console.WriteLine("  quit                - exit");
        Console.WriteLine();
    }

    /// <summary>
    /// Lists available prompts (filters out prompts from test/everything server).
    /// </summary>
    public string ListPrompts()
    {
        if (_availablePrompts.Count == 0) return "No prompts available.";

        // Filter out everything server's test prompts
        var filteredPrompts = _availablePrompts
            .Where(p => !p.Name.StartsWith("simple-") &&
                       !p.Name.StartsWith("args-") &&
                       !p.Name.StartsWith("completable-") &&
                       !p.Name.StartsWith("resource-"))
            .ToList();

        if (filteredPrompts.Count == 0) return "No prompts available.";

        var lines = new List<string> { "Available prompts:" };
        foreach (var p in filteredPrompts)
        {
            var args = p.Arguments.Count > 0
                ? string.Join(", ", p.Arguments.Select(a => $"{a.Name}{(a.Required == true ? "" : "?")}"))
                : "none";
            lines.Add($"  /prompt {p.Name} {args}");
            if (!string.IsNullOrEmpty(p.Description))
                lines.Add($"    {p.Description}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Lists available resources.
    /// </summary>
    public string ListResources()
    {
        if (_availableResources.Count == 0) return "No resources available.";
        var lines = new List<string> { "Available resources:" };
        foreach (var r in _availableResources)
        {
            lines.Add($"  @{r.Name}  ({r.Uri})");
            if (!string.IsNullOrEmpty(r.Title))
                lines.Add($"    {r.Title}");
        }
        return string.Join("\n", lines);
    }
}
