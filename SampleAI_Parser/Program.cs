using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Azure.AI.OpenAI;
using Azure.Search.Documents;
using Azure.Search.Documents.Indexes;
using Azure.Search.Documents.Indexes.Models;
using System.Text;              // StringBuilder
using Azure;               // AzureKeyCredential
using UglyToad.PdfPig.Content;    // Page
using Azure.Search.Documents.Models;  // SearchDocument, IndexDocumentsBatch   
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;  // <-- Diese Zeile!
using Microsoft.Extensions.Configuration.EnvironmentVariables;

string? _db;
string? _openAIClientUrl;
string? _openAIClientPassword;
string? _searchClientUrl;
string? _searchClientPassword;
string? _embeddingClient;


 var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json")
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

_db = configuration.GetConnectionString("AzureSQL")
        ?? throw new InvalidOperationException("Parameter 'AzureSQL' not found in configuration");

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

        
string connectionString = _db; 
var containerClient = new BlobContainerClient(connectionString, "samplecontainercontractsapi");
var documents = new List<(string Name, string Text)>();

await foreach (BlobItem blobItem in containerClient.GetBlobsAsync())
{
    var blobClient = containerClient.GetBlobClient(blobItem.Name);

    // Stream → using
    using var stream = new MemoryStream();
    await blobClient.DownloadToAsync(stream);
    stream.Position = 0;
    //using var content = new StreamReader(stream).ReadToEnd();

    // Verarbeitung...
    // 1. Text extrahieren: PDFs sind binäre Dateien – mit StreamReader kriegst du nur Unfug. 
    // Du musst den Text mit einer PDF-Library extrahieren. PdfPig
    using var pdf = PdfDocument.Open(stream);
    var sb = new StringBuilder();
    foreach (Page page in pdf.GetPages())
    {
        string text = ContentOrderTextExtractor.GetText(page);
        sb.AppendLine(text);
        Console.WriteLine($"[{blobItem.Name}] Seite: {text.Substring(0, Math.Min(100, text.Length))}...");
    }
    documents.Add((blobItem.Name, sb.ToString()));
}
// 2. Chunks schneiden
var documentParts = new List<(string Name, string Chunk)>();
foreach (var doc in documents)
{
    var length = doc.Text.Length;
    const int chunkLength = 1500;
    if (length > chunkLength)
    {
        //var numberChunks = Math.Ceiling(length / chunkLength);
        var numberChunks = (int)Math.Ceiling((double)length / chunkLength);
        // Math.Celing: result= 1   > Match.Ceiling = 1
        // Math.Celing: result= 1.2 > Match.Ceiling = 2;
        // Math.Celing: result= 1.9 > Match.Ceiling = 2; 
        var position = 0;
        for (var i = 1; i <= numberChunks; i++)
        {
            //last chunk
            if (i == numberChunks)
            {
                documentParts.Add(($"{doc.Name}_{i}", doc.Text.Substring(position)));
            }
            else
            {
                documentParts.Add(($"{doc.Name}_{i}", doc.Text.Substring(position, chunkLength)));
                position = position + chunkLength;
            }

        }
    }
    else
    {
        documentParts.Add(($"{doc.Name}_1", doc.Text));
    }

}
// 3. Embeddings generieren: we transform every chunk into a vector. AI process fater numbers than words.

// FoundryIQ > text-embedding-3-small > Endpoint + Key
var openAIClient = new AzureOpenAIClient(
    new Uri(_openAIClientUrl),
    new AzureKeyCredential(_openAIClientPassword));

var embeddingClient = openAIClient.GetEmbeddingClient(_embeddingClient);

// We make an array only of the chunks
// the Alle Chunks in einem Batch (max. 2048 pro Request)
const int maxBatchChunks = 2048;
var chunkTexts = documentParts.Select(d => d.Chunk).ToArray();
var batchesChunks = (int)Math.Ceiling((double)chunkTexts.Length / maxBatchChunks);
var embeddedDocuments = new List<(string Name, string Text, float[] Vector)>();
for (int j = 0; j < batchesChunks; j++)
{
    var batch = chunkTexts.Skip(j * maxBatchChunks).Take(maxBatchChunks).ToArray();
    var result = await embeddingClient.GenerateEmbeddingsAsync(batch);
    var embeddings = result.Value;  // ← OpenAIEmbeddingCollection
                                    // Ergebnis: (Name, Text, Vector)

    for (int i = 0; i < embeddings.Count; i++)
    {
        int globalIndex = j * maxBatchChunks + i;
        embeddedDocuments.Add((documentParts[globalIndex].Name,
                               documentParts[globalIndex].Chunk,
                               embeddings[i].ToFloats().ToArray()));
        Console.WriteLine($"Embedding: {documentParts[globalIndex].Name} → {embeddings[i].ToFloats().Length} Dimensionen");
    }
}


// 4. In Azure AI Search Index uploaden
// Settings fro Azure Portal > 
// --- Verbindung (aus dem Azure-Portal: AI Search → Overview) ---
var searchEndpoint = new Uri(_searchClientUrl);
var adminKey = new AzureKeyCredential(_searchClientPassword);

// --- 1. Index anlegen (einmalig) ---
var indexClient = new SearchIndexClient(searchEndpoint, adminKey);

var vectorSearch = new VectorSearch
{
    Algorithms = { new HnswAlgorithmConfiguration("hnsw-algo") },
    Profiles = { new VectorSearchProfile("vector-profile", "hnsw-algo") }
};

var index = new SearchIndex("contracts-index")
{
    Fields =
        {
            new SimpleField("id", SearchFieldDataType.String) { IsKey = true, IsFilterable = true },
            new SearchableField("name") { IsFilterable = true },
            new SearchableField("text"),
            new VectorSearchField("embedding", vectorSearchDimensions: 1536, vectorSearchProfileName: "vector-profile")
        },
    VectorSearch = vectorSearch
};

await indexClient.CreateOrUpdateIndexAsync(index);

// --- 2. Dokumente hochladen ---
var searchClient = indexClient.GetSearchClient("contracts-index");

var searchDocs = embeddedDocuments.Select(d => new SearchDocument
{
    ["id"] = SanitizeKey(d.Name), //Azure AI Search erlaubt im id-Feld (Key) nur: Buchstaben, Ziffern, _, -, =. Deine Dateinamen haben Leerzeichen, Klammern, Umlaute → abgelehnt.
    ["name"] = d.Name,
    ["text"] = d.Text,
    ["embedding"] = d.Vector
}).ToArray();

// Max. 1000 Dokumente pro Request
for (int i = 0; i < searchDocs.Length; i += 1000)
{
    var batch = searchDocs.Skip(i).Take(1000).ToArray();
    var result = await searchClient.IndexDocumentsAsync(IndexDocumentsBatch.Upload(batch));
    Console.WriteLine($"Uploaded: {result.Value.Results.Count(r => r.Succeeded)} / {result.Value.Results.Count}");
}

// containerClient, blobClient, blobItem → kein using nötig   
// Client = kein using, Stream = using: 
// Die implementieren nicht IDisposable, weil sie nur leichte Referenz-Wrapper sind (halten eine Connection String + URI, keine offenen Sockets/Streams).


static string SanitizeKey(string input)
{
    // Umlaute zerlegen: ä → a + ̈, ü → u + ̈
    var normalized = input.Normalize(System.Text.NormalizationForm.FormD);
    // Combining Marks (die ̈) entfernen
    var ascii = new string(normalized
        .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) 
                   != System.Globalization.UnicodeCategory.NonSpacingMark)
        .ToArray());
    // Nur erlaubte Zeichen behalten
    return new string(ascii.Select(c =>
        (char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '=') ? c : '_').ToArray());
}