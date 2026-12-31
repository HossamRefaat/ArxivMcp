using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace MCP_server;

class Program
{
    /// <summary>
    /// Entry point: starts the MCP server over stdio, exposing the arXiv
    /// tools (search_papers, extract_info), two resources (available folders,
    /// papers on a topic), and one prompt template to any connected client.
    /// </summary>
    static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        // Route host log messages to stderr; stdout is reserved for the
        // JSON-RPC protocol over the stdio transport.
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Information);

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly()
            .WithResourcesFromAssembly()
            .WithPromptsFromAssembly();

        var app = builder.Build();
        await app.RunAsync();
    }
}