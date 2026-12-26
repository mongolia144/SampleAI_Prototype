using Microsoft.Extensions.Configuration;       // <-- Diese Zeile!
using Microsoft.Extensions.Configuration.Json;  // <-- Diese Zeile!
using Microsoft.Extensions.Configuration.EnvironmentVariables;  // <-- Diese Zeile!
using Spectre.Console;
using Spectre.Console.Cli;


var app = new CommandApp<SearchCommand>();
app.Configure(config =>
{
    config.SetApplicationName("contract-search");
});
return app.Run(args);   