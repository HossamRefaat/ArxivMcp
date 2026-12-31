using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using ModelContextProtocol.Server;

namespace MCP_server;

[McpServerToolType]
[McpServerResourceType]
[McpServerPromptType]
public static class ArxivTools
{
    private static readonly string PAPER_DIR = Path.Combine(
        AppContext.BaseDirectory,
        "..", "..", "..", "..", "papers"
    );
    private static readonly HttpClient HttpClient = new HttpClient();
    private const string ARXIV_API_URL = "http://export.arxiv.org/api/query";

    static ArxivTools()
    {
        string fullPath = Path.GetFullPath(PAPER_DIR);
        if (!Directory.Exists(fullPath))
        {
            Directory.CreateDirectory(fullPath);
        }
    }

    /// <summary>
    /// Searches the arXiv API for papers matching a topic, saves their
    /// details (title, authors, summary, PDF link, date) to
    /// papers/{topic}/papers_info.json, and returns the list of paper IDs.
    /// </summary>
    [McpServerTool(Name = "search_papers"), Description("Search for papers on arXiv based on a topic and store their information.")]
    public static async Task<List<string>> SearchPapers(string topic, int maxResults = 5)
    {
        // Build arXiv API query
        string query = $"search_query=all:{Uri.EscapeDataString(topic)}&start=0&max_results={maxResults}&sortBy=relevance&sortOrder=descending";
        string url = $"{ARXIV_API_URL}?{query}";

        // Fetch results
        string xmlResponse = await HttpClient.GetStringAsync(url);
        var feed = XDocument.Parse(xmlResponse);
        XNamespace atom = "http://www.w3.org/2005/Atom";
        XNamespace arxiv = "http://arxiv.org/schemas/atom";

        var papers = feed.Descendants(atom + "entry").ToList();

        // Create directory for this topic
        string safeTopic = topic.ToLower().Replace(" ", "_");
        string path = Path.Combine(PAPER_DIR, safeTopic);
        Directory.CreateDirectory(path);

        string filePath = Path.Combine(path, "papers_info.json");

        // Load existing papers info
        Dictionary<string, object> papersInfo;
        try
        {
            string jsonString = File.ReadAllText(filePath);
            papersInfo = JsonSerializer.Deserialize<Dictionary<string, object>>(jsonString)
                         ?? new Dictionary<string, object>();
        }
        catch (FileNotFoundException)
        {
            papersInfo = new Dictionary<string, object>();
        }
        catch (JsonException)
        {
            papersInfo = new Dictionary<string, object>();
        }

        // Process each paper
        var paperIds = new List<string>();
        foreach (var entry in papers)
        {
            string id = entry.Element(atom + "id")?.Value ?? "";
            string shortId = id.Split('/').Last(); // e.g., "http://arxiv.org/abs/2402.13499v1" -> "2402.13499v1"
            paperIds.Add(shortId);

            string title = entry.Element(atom + "title")?.Value?.Trim() ?? "";
            string summary = entry.Element(atom + "summary")?.Value?.Trim() ?? "";
            string published = entry.Element(atom + "published")?.Value ?? "";
            string pdfUrl = entry.Elements(atom + "link")
                .FirstOrDefault(l => l.Attribute("title")?.Value == "pdf")?
                .Attribute("href")?.Value ?? "";

            var authors = entry.Elements(atom + "author")
                .Select(a => a.Element(atom + "name")?.Value ?? "")
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();

            var paperInfo = new Dictionary<string, object>
            {
                ["title"] = title,
                ["authors"] = authors,
                ["summary"] = summary,
                ["pdf_url"] = pdfUrl,
                ["published"] = published.Split('T')[0] // Just the date part
            };
            papersInfo[shortId] = paperInfo;
        }

        // Save updated papers_info to json file
        var options = new JsonSerializerOptions { WriteIndented = true };
        string updatedJson = JsonSerializer.Serialize(papersInfo, options);
        File.WriteAllText(filePath, updatedJson);

        // stdout is reserved for the JSON-RPC protocol; route diagnostics to stderr
        Console.Error.WriteLine($"Results are saved in: {filePath}");

        return paperIds;
    }

    /// <summary>
    /// Looks up a previously saved paper by its arXiv ID across all topic
    /// directories and returns its stored details as JSON, or a message
    /// saying no saved information exists for that paper.
    /// </summary>
    [McpServerTool(Name = "extract_info"), Description("Search for information about a specific paper across all topic directories.")]
    public static string ExtractInfo(string paperId)
    {
        if (!Directory.Exists(PAPER_DIR))
        {
            return $"There's no saved information related to paper {paperId}.";
        }

        foreach (var dir in Directory.GetDirectories(PAPER_DIR))
        {
            string filePath = Path.Combine(dir, "papers_info.json");
            if (File.Exists(filePath))
            {
                try
                {
                    string jsonString = File.ReadAllText(filePath);
                    var papersInfo = JsonSerializer.Deserialize<Dictionary<string, object>>(jsonString);
                    if (papersInfo != null && papersInfo.ContainsKey(paperId))
                    {
                        return JsonSerializer.Serialize(papersInfo[paperId], new JsonSerializerOptions { WriteIndented = true });
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine($"Error reading {filePath}: {e.Message}");
                    continue;
                }
            }
        }

        return $"There's no saved information related to paper {paperId}.";
    }

    // ===================== Resources =====================

    [McpServerResource(UriTemplate = "papers://folders", Name = "available_folders", Title = "Available Topics", MimeType = "text/markdown")]
    public static string GetAvailableFolders()
    {
        var folders = new List<string>();

        if (Directory.Exists(PAPER_DIR))
        {
            foreach (var topicDir in Directory.GetDirectories(PAPER_DIR))
            {
                var papersFile = Path.Combine(topicDir, "papers_info.json");
                if (File.Exists(papersFile))
                {
                    folders.Add(Path.GetFileName(topicDir));
                }
            }
        }

        var content = "# Available Topics\n\n";
        if (folders.Count > 0)
        {
            foreach (var folder in folders)
            {
                content += $"- {folder}\n";
            }
            content += $"\nUse @{folders[0]} to access papers in that topic.\n";
        }
        else
        {
            content += "No topics found.\n";
        }

        return content;
    }

    [McpServerResource(UriTemplate = "papers://{topic}", Name = "topic_papers", Title = "Papers on a Topic", MimeType = "text/markdown")]
    public static string GetTopicPapers(string topic)
    {
        var topicDir = topic.ToLower().Replace(" ", "_");
        var papersFile = Path.Combine(PAPER_DIR, topicDir, "papers_info.json");

        if (!File.Exists(papersFile))
        {
            return $"# No papers found for topic: {topic}\n\nTry searching for papers on this topic first.";
        }

        try
        {
            string jsonString = File.ReadAllText(papersFile);
            var papersData = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, object>>>(jsonString);

            var content = $"# Papers on {topic.Replace('_', ' ').ToUpper()}\n\n";
            content += $"Total papers: {papersData.Count}\n\n";

            foreach (var (paperId, paperInfo) in papersData)
            {
                string title = paperInfo.TryGetValue("title", out var titleObj) ? titleObj.ToString() ?? "" : "";
                content += $"## {title}\n";
                content += $"- **Paper ID**: {paperId}\n";

                // authors is deserialized as a JsonElement array
                if (paperInfo.TryGetValue("authors", out var authorsObj) && authorsObj is JsonElement authorsJson && authorsJson.ValueKind == JsonValueKind.Array)
                {
                    var authors = authorsJson.EnumerateArray().Select(a => a.GetString() ?? "").ToList();
                    content += $"- **Authors**: {string.Join(", ", authors)}\n";
                }
                else
                {
                    content += "- **Authors**: \n";
                }

                string published = paperInfo.TryGetValue("published", out var pubObj) ? pubObj.ToString() ?? "" : "";
                content += $"- **Published**: {published}\n";

                string pdfUrl = paperInfo.TryGetValue("pdf_url", out var urlObj) ? urlObj.ToString() ?? "" : "";
                content += $"- **PDF URL**: [{pdfUrl}]({pdfUrl})\n\n";

                string summary = paperInfo.TryGetValue("summary", out var sumObj) ? sumObj.ToString() ?? "" : "";
                content += $"### Summary\n{(summary.Length > 500 ? summary[..500] + "..." : summary)}\n\n";
                content += "---\n\n";
            }

            return content;
        }
        catch (JsonException)
        {
            return $"# Error reading papers data for {topic}\n\nThe papers data file is corrupted.";
        }
    }

    // ===================== Prompts =====================

    /// <summary>Generate a prompt for finding and discussing academic papers on a specific topic.</summary>
    [McpServerPrompt(Name = "prompt_research_paper")]
    public static string GenerateResearchPrompt(string topic, int numPapers = 5)
    {
        return $"""
            Search for {numPapers} academic papers about '{topic}' using the search_papers tool. Follow these instructions:
            1. First, search for papers using search_papers(topic='{topic}', max_results={numPapers})
            2. For each paper found, extract and organize the following information:
               - Paper title
               - Authors
               - Publication date
               - Brief summary of the key findings
               - Main contributions or innovations
               - Methodologies used
               - Relevance to the topic '{topic}'

            3. Provide a comprehensive summary that includes:
               - Overview of the current state of research in '{topic}'
               - Common themes and trends across the papers
               - Key research gaps or areas for future investigation
               - Most impactful or influential papers in this area

            4. Organize your findings in a clear, structured format with headings and bullet points for easy readability.

            Please present both detailed information about each paper and a high-level synthesis of the research landscape in {topic}.
            """;
    }
}