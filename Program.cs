using System;
using System.IO;
using System.Threading.Tasks;
using DotNetEnv;
using MCP_Client;

namespace MCP_Client;

class Program
{
    /// <summary>
    /// Entry point: loads the LLM API key from .env, connects to every
    /// MCP server listed in server_config.json (launching each as a stdio
    /// subprocess), aggregates their tools, and starts the interactive chat loop.
    /// </summary>
    static async Task Main(string[] args)
    {
        // Load .env file from project root
        var envPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".env");
        if (File.Exists(envPath))
        {
            Env.Load(envPath);
        }
        else
        {
            // Fallback: try current directory
            Env.Load();
        }

        // Read from environment variables for security
        // Get your API key from: https://aistudio.google.com/apikey
        var llmApiKey = Environment.GetEnvironmentVariable("LLM_API_KEY");

        Console.WriteLine("Starting Multi-Server MCP Client with LLM (AI Studio API Key)...");

        if (string.IsNullOrEmpty(llmApiKey))
        {
            Console.WriteLine("ERROR: LLM_API_KEY not set in .env file or environment");
            Console.WriteLine("Create .env file with: LLM_API_KEY=your-key-here");
            Console.WriteLine("Get your key from: https://aistudio.google.com/apikey");
            return;
        }

        // Resolve server_config.json next to the running binary, falling back
        // to the current directory when run from the project root.
        var configPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "server_config.json");
        if (!File.Exists(configPath))
        {
            configPath = "server_config.json";
        }

        if (!File.Exists(configPath))
        {
            Console.WriteLine($"ERROR: server_config.json not found (looked for '{configPath}')");
            return;
        }

        try
        {
            await using var chatClient = new MultiServerMcpChatClient(llmApiKey, "gemini-3.5-flash-lite");

            // Connect to all configured servers and discover their tools
            await chatClient.ConnectToServersAsync(configPath);

            // Start interactive chat loop
            await chatClient.ChatLoopAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fatal error: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
        }
    }
}
