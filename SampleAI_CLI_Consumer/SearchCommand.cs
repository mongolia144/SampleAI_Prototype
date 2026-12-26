

using Azure;
using Azure.AI.OpenAI;
using Azure.Search.Documents;
using Azure.Search.Documents.Models;
using Microsoft.Data.SqlClient;
using OpenAI.Chat;
using Spectre.Console;
using Spectre.Console.Cli;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;  // <-- Diese Zeile!
using Microsoft.Extensions.Configuration.EnvironmentVariables;  // <-- Diese Zeile!

public class SearchCommand : AsyncCommand<SearchCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [CommandArgument(0, "<question>")]
        public required string Question { get; set; }
    }

    private  string? _db;
    private  string? _openAIClientUrl;
    private  string? _openAIClientPassword;
    private  string? _searchClientUrl;
    private  string? _searchClientPassword;
    private  string? _embeddingClient;
    private  string? _chatClient;


    public SearchCommand()
    {
        
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken ct)
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json")
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        _openAIClientUrl = configuration["OpenAIClientUrl"]
        ?? throw new InvalidOperationException("Parameter 'OpenAIClientUrl' not found in configuration");

        _openAIClientPassword = configuration["OpenAIClientPassword"]
        ?? throw new InvalidOperationException("Parameter 'OpenAIClientPassword' not found in configuration");

        _searchClientUrl = configuration["SearchClientUrl"]
        ?? throw new InvalidOperationException("Parameter 'SearchClientUrl' not found in configuration");

        _searchClientPassword = configuration["SearchClientPassword"]
        ?? throw new InvalidOperationException("Parameter 'SearchClientPassword' not found in configuration");

        _embeddingClient = configuration["EmbeddingClient"]
        ?? throw new InvalidOperationException("Parameter 'EmbeddingClient' not found in configuration");

        _chatClient = configuration["ChatClient"]
        ?? throw new InvalidOperationException("Parameter 'ChatClient' not found in configuration");
        

        if (_openAIClientUrl != null && _openAIClientPassword != null && _searchClientUrl != null && _searchClientPassword != null && _openAIClientPassword != null && _embeddingClient != null && _chatClient != null)
        {
            var question = settings.Question;
            AnsiConsole.MarkupLine($"[green]Frage:[/] {question}\n");
            
            var openAIClient = new AzureOpenAIClient(
                new Uri(_openAIClientUrl),
                new AzureKeyCredential(_openAIClientPassword));
            var embeddingClient = openAIClient.GetEmbeddingClient(_embeddingClient);
            var chatClient = openAIClient.GetChatClient(_chatClient);

            var searchClient = new SearchClient(
                new Uri(_searchClientUrl),
                "contracts-index",
                new AzureKeyCredential(_searchClientPassword));

            // --- 1. Router: RAG oder SQL? ---
            var routerResult = await chatClient.CompleteChatAsync(new List<ChatMessage>
            {
                new SystemChatMessage("Klassifiziere die Frage als 'rag' (Verträge/PDFs) oder 'sql' (Business-Daten: Kunden, Verkäufe, Filme, Abonnements, Vorstellungen). Antworte NUR mit einem Wort: rag oder sql."),
                new UserChatMessage(question)
            });
            var route = routerResult.Value.Content[0].Text.Trim().ToLower();
            AnsiConsole.MarkupLine($"[dim]Route: {route}[/]\n");

            if (route.Contains("rag"))
                await DoRagSearch(chatClient, embeddingClient, searchClient, question, ct);
            else
                await DoSqlQuery(chatClient, question, ct);
        }


        return 0;
    }

    private async Task DoRagSearch(ChatClient chatClient, OpenAI.Embeddings.EmbeddingClient embeddingClient, SearchClient searchClient, string question, CancellationToken ct)
    {
        var queryResult = await embeddingClient.GenerateEmbeddingAsync(question, cancellationToken: ct);
        var queryVector = queryResult.Value.ToFloats().ToArray();

        var results = await searchClient.SearchAsync<SearchDocument>(
            null,
            new SearchOptions
            {
                Size = 3,
                VectorSearch = new VectorSearchOptions
                {
                    Queries = { new VectorizedQuery(queryVector) { KNearestNeighborsCount = 3, Fields = { "embedding" } } }
                }
            });

        var chunks = new List<string>();
        var sources = new List<string>();
        await foreach (SearchResult<SearchDocument> result in results.Value.GetResultsAsync())
        {
            chunks.Add(result.Document["text"]?.ToString() ?? "");
            sources.Add($"{result.Document["name"]?.ToString()} (Score: {result.Score?.ToString("F3") ?? "N/A"})");
        }

        if (chunks.Count == 0)
        {
            AnsiConsole.MarkupLine("[red]Keine relevanten Dokumente gefunden.[/]");
            return;
        }

        var chatResult = await chatClient.CompleteChatAsync(new List<ChatMessage>
        {
            new SystemChatMessage("Du bist ein Assistent für Vertragsfragen. Antworte ausschließlich auf Basis des Kontexts. Falls nicht enthalten: 'Diese Information ist nicht in den Verträgen enthalten.' Antworte auf Deutsch."),
            new UserChatMessage($"Kontext:\n{string.Join("\n\n---\n\n", chunks)}\n\nFrage: {question}")
        }, cancellationToken: ct);

        AnsiConsole.MarkupLine($"[green]Antwort:[/] {chatResult.Value.Content[0].Text}\n");
        AnsiConsole.MarkupLine("[dim]Quellen:[/]");
        foreach (var s in sources) AnsiConsole.MarkupLine($"[dim]  • {s}[/]");
    }

    private async Task DoSqlQuery(ChatClient chatClient, string question, CancellationToken ct)
    {

        const string Schema = @"
            TABLE customers (id, name, email, city, registered_date)
            TABLE films (id, title, genre, release_date, price)
            TABLE sales (id, customer_id, film_id, amount, sale_date, channel)
            TABLE subscriptions (id, customer_id, plan, start_date, end_date, status)
            TABLE screenings (id, film_id, venue, screening_date, total_seats, seats_sold)";
        
        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json")
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        _db = configuration.GetConnectionString("AzureSQL")
        ?? throw new InvalidOperationException("Parameter 'AzureSQL' not found in configuration");

        string? ConnStr = _db;


        // --- 1. Frage → SQL ---
        var sqlResult = await chatClient.CompleteChatAsync(new List<ChatMessage>
        {
            new SystemChatMessage("Generiere NUR eine SQL-Query (T-SQL) basierend auf dem Schema. Keine Erklärungen, kein Markdown. Schema:\n" + Schema),
            new UserChatMessage(question)
        }, cancellationToken: ct);

        var sqlQuery = sqlResult.Value.Content[0].Text.Trim();
        // Markdown-Codeblöcke entfernen (falls das Modell trotzdem welche einfügt)
        if (sqlQuery.StartsWith("```"))
            sqlQuery = sqlQuery.Replace("```sql", "").Replace("```", "").Trim();

        AnsiConsole.MarkupLine($"[dim]SQL:[/] {sqlQuery}\n");

        // --- 2. SQL ausführen ---
        var rows = new List<string>();
        using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync(ct);
        using var cmd = new SqlCommand(sqlQuery, conn) { CommandTimeout = 30 };
        using var reader = await cmd.ExecuteReaderAsync(ct);

        // Header
        var headers = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
            headers.Add(reader.GetName(i));
        rows.Add(string.Join(" | ", headers));

        while (await reader.ReadAsync(ct))
        {
            var row = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
                row.Add(reader[i]?.ToString() ?? "NULL");
            rows.Add(string.Join(" | ", row));
        }

        if (rows.Count <= 1)
        {
            AnsiConsole.MarkupLine("[yellow]Keine Daten gefunden.[/]");
            return;
        }

        // --- 3. Ergebnis → Antwort ---
        var answerResult = await chatClient.CompleteChatAsync(new List<ChatMessage>
        {
            new SystemChatMessage("Formuliere eine kurze, natürliche Antwort auf Deutsch basierend auf den Daten. Antworte NUR mit der Antwort."),
            new UserChatMessage($"Frage: {question}\nDaten:\n{string.Join("\n", rows)}")
        }, cancellationToken: ct);

        AnsiConsole.MarkupLine($"[green]Antwort:[/] {answerResult.Value.Content[0].Text}\n");
        AnsiConsole.MarkupLine($"[dim]({rows.Count - 1} Zeilen)[/]");
    }
}