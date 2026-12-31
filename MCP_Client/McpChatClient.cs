using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MCP_Client;

public class McpChatClient
{
    private readonly McpClient _mcpClient;
    private readonly LlmRestClient _llmClient;
    private List<McpClientTool> _availableTools = new();

    /// <summary>
    /// Creates a chat client that bridges an MCP server's tools with an LLM.
    /// </summary>
    public McpChatClient(McpClient mcpClient, string llmApiKey, string model = "gemini-1.5-pro")
    {
        _mcpClient = mcpClient;
        _llmClient = new LlmRestClient(llmApiKey, model);
    }

    /// <summary>
    /// Connects to the MCP server and caches the list of available tools so they
    /// can later be handed to the model as function declarations.
    /// </summary>
    public async Task ConnectAsync()
    {
        var toolsResponse = await _mcpClient.ListToolsAsync();
        _availableTools = toolsResponse.ToList();

        Console.WriteLine($"\nConnected to server with tools: {string.Join(", ", _availableTools.Select(t => t.Name))}");
    }

    /// <summary>
    /// Sends a user query to the LLM and runs the agentic tool-calling loop:
    /// while the model requests tools, it invokes them through the MCP client,
    /// feeds the results back to the model, and stops when it produces a final
    /// text answer, which is printed to the console.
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
            // Convert MCP tools to LLM function declarations
            var functionDeclarations = _availableTools.Select(t => new FunctionDeclaration
            {
                Name = t.Name,
                Description = t.Description,
                Parameters = JsonSerializer.Deserialize<object>(t.JsonSchema.ValueKind == JsonValueKind.Undefined ? "{}" : t.JsonSchema.GetRawText())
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

            // Print any text responses
            foreach (var part in textParts)
            {
                Console.WriteLine(part.GetProperty("text").GetString());
            }

            if (!functionCalls.Any())
            {
                continueQuery = false;
                continue;
            }

            // Add model's response to conversation
            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "model",
                ["parts"] = parts.Select(p => p.Clone()).ToArray()
            });

            // Execute each function call
            var functionResponses = new List<object>();
            foreach (var fc in functionCalls)
            {
                var functionCall = fc.GetProperty("functionCall");
                var toolName = functionCall.GetProperty("name").GetString();
                var args = functionCall.GetProperty("args");

                var argsDict = args.EnumerateObject().ToDictionary(
                    kvp => kvp.Name,
                    kvp => kvp.Value);

                Console.WriteLine($"Calling tool {toolName} with args {JsonSerializer.Serialize(argsDict)}");

                try
                {
                    // Convert args to the format expected by MCP client
                    var mcpArgs = new Dictionary<string, object?>();
                    foreach (var kvp in argsDict)
                    {
                        mcpArgs[kvp.Key] = JsonSerializer.Deserialize<object>(kvp.Value.GetRawText());
                    }

                    var result = await _mcpClient.CallToolAsync(toolName, mcpArgs);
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

            // Add function responses to conversation
            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "user",
                ["parts"] = functionResponses.ToArray()
            });
        }
    }

    /// <summary>
    /// Runs the interactive chat loop: repeatedly prompts for a query, processes
    /// it via ProcessQueryAsync, and keeps going until the user types "quit".
    /// </summary>
    public async Task ChatLoopAsync()
    {
        Console.WriteLine("\nMCP Chatbot Started with LLM!");
        Console.WriteLine("Type your queries or 'quit' to exit.");

        while (true)
        {
            try
            {
                Console.Write("\nQuery: ");
                string? query = Console.ReadLine()?.Trim();

                if (string.IsNullOrEmpty(query)) continue;
                if (query.Equals("quit", StringComparison.OrdinalIgnoreCase)) break;

                await ProcessQueryAsync(query);
                Console.WriteLine();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\nError: {ex.Message}");
            }
        }
    }
}