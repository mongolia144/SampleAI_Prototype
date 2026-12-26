# SampleAI Prototype

A prototype demonstrating how a company can use AI to quickly answer questions about **internal documentation** (contracts, policies) and **business data** (sales, screenings, subscriptions) — all through a single natural-language CLI.

## Architecture

```
┌─────────────────────────────────────────────────────────────────────┐
│                        SampleAI_Prototype                           │
├─────────────────────────────────────────────────────────────────────┤
│                                                                     │
│  ┌──────────────────┐         ┌───────────────────────────────┐     │
│  │  SampleAI_Parser │         │   SampleAI_CLI_Consumer       │     │
│  │  (one-time)      │         │   (interactive)               │     │
│  │                  │         │                               │     │
│  │  • Read PDFs     │         │  • Natural-language question  │     │
│  │  • Extract text  │         │  • AI Router (RAG or SQL?)    │     │
│  │  • Chunk         │         │  • RAG: Vector search → LLM   │     │
│  │  • Embed         │         │  • SQL: LLM → T-SQL → Answer  │     │
│  │  • Index         │         │  • Natural-language answer    │     │
│  └────────┬─────────┘         └──────────────┬────────────────┘     │
│           │                                  │                      │
│           ▼                                  ▼                      │
│  ┌─────────────────┐  ┌──────────────┐  ┌──────────────────┐        │
│  │ Azure Blob      │  │ Azure AI     │  │ Azure SQL        │        │
│  │ Storage (PDFs)  │  │ Search       │  │ (business data)  │        │
│  └─────────────────┘  │ (vectors)    │  └──────────────────┘        │
│                        └──────────────┘                             │
│  ┌─────────────────────────────────────────────────────────────┐    │
│  │              Azure OpenAI (Foundry)                         │    │
│  │   • text-embedding-3-small  • Chat (GPT)                    │    │
│  └─────────────────────────────────────────────────────────────┘    │
└─────────────────────────────────────────────────────────────────────┘
```

## How It Works

### 1. Ingestion (SampleAI_Parser)

Run once to populate the search index:

1. Downloads all PDFs from an Azure Blob Storage container
2. Extracts text page-by-page using **PdfPig**
3. Splits text into ~1500-character chunks
4. Generates 1536-dimension embeddings via **Azure OpenAI** (`text-embedding-3-small`)
5. Uploads chunks + vectors to **Azure AI Search** (HNSW index)

### 2. Query (SampleAI_CLI_Consumer)

Interactive CLI that accepts a natural-language question:

1. **Router** — an LLM call classifies the question as `rag` (documents) or `sql` (business data)
2. **RAG path** — embeds the question, performs a vector search (top-3), feeds the chunks to the LLM for a grounded answer with sources
3. **SQL path** — the LLM generates a T-SQL query against the schema, executes it against Azure SQL, then formulates a natural-language answer from the results

## Example Sessions

### Document query (RAG)

```
$ dotnet run -- "Was ist die Selbstbeteiligung bei Wasserschaden?"

Frage: Was ist die Selbstbeteiligung bei Wasserschaden?
Route: rag
Antwort: Die Selbstbeteiligung bei Wasserschaden beträgt 1.000 €.
Quellen:
  • Versicherung_Basis.pdf_3 (Score: 0.842)
```



### Business data query (SQL)

```
$ dotnet run -- "Wie voll war der Kinosaal am 20. Dezember?"

Frage: Wie voll war der Kinosaal am 20. Dezember?
Route: sql
SQL: SELECT s.id AS screening_id, s.screening_date, s.venue, f.title AS film_title,
            s.seats_sold, s.total_seats,
            CASE WHEN s.total_seats > 0 THEN CAST(s.seats_sold * 100.0 / s.total_seats AS DECIMAL(5,2)) ELSE NULL END AS occupancy_percent
     FROM screenings s LEFT JOIN films f ON f.id = s.film_id
     WHERE DATEPART(day, s.screening_date) = 20 AND DATEPART(month, s.screening_date) = 12
     ORDER BY s.screening_date, s.venue;
Antwort: Am 20. Dezember waren die Säle sehr voll: CineStar München 98,67% (148/150),
         Kino am Alexanderplatz, Berlin 97,50% (195/200).
```

![RAG example](docs/screenshots/rag-example.png)

![SQL example](docs/screenshots/sql-example.png)

## Prerequisites

- .NET 10 SDK
- Azure account with:
  - **Azure Blob Storage** (container with PDFs)
  - **Azure AI Search** (vector search enabled)
  - **Azure OpenAI / AI Foundry** (embedding + chat deployment)
  - **Azure SQL Database** (with business tables)

## Configuration

All connection strings and endpoint URLs are read from `appsettings.json` (committed, placeholders) and `appsettings.Development.json` (gitignored, real values).

| Key | Purpose |
|-----|---------|
| `AzureSQL` | Connection string to Azure SQL |
| `OpenAIClientUrl` | Azure OpenAI endpoint |
| `OpenAIClientPassword` | Azure OpenAI API key |
| `SearchClientUrl` | Azure AI Search endpoint |
| `SearchClientPassword` | Azure AI Search admin key |
| `EmbeddingClient` | Embedding deployment name |
| `ChatClient` | Chat deployment name |

## Project Structure

```
SampleAI_Prototype/
├── SampleAI_Parser/
│   ├── Program.cs              # Ingestion pipeline
│   ├── appsettings.json
│   └── SampleAI_Parser.csproj
├── SampleAI_CLI_Consumer/
│   ├── Program.cs              # CLI entry point
│   ├── SearchCommand.cs        # Router + RAG + SQL logic
│   ├── appsettings.json
│   └── SampleAI_CLI_Consumer.csproj
└── README.md
```

## Usage

```bash
# 1. Ingest documents (one-time or after adding new PDFs)
cd SampleAI_Parser
dotnet run

# 2. Ask questions
cd SampleAI_CLI_Consumer
dotnet run -- "your question here"
```

## Tech Stack

| Component | Technology |
|-----------|-----------|
| Language | C# / .NET 10 |
| PDF Parsing | PdfPig |
| Embeddings | Azure OpenAI (`text-embedding-3-small`) |
| Vector Search | Azure AI Search (HNSW) |
| Business Data | Azure SQL (T-SQL) |
| CLI UI | Spectre.Console |
| Config | Microsoft.Extensions.Configuration |

## Disclaimer

This is a **prototype** for demonstration purposes. It is not production-ready. Secrets are managed via gitignored config files.   