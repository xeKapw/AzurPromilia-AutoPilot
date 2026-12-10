using Apap.Server;

var builder = WebApplication.CreateBuilder(args);
var token = builder.Configuration["KIBO_TOKEN"];
var routesDirectory = builder.Configuration["route-dir"];

if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(routesDirectory))
{
    Console.Error.WriteLine("Set KIBO_TOKEN and pass --route-dir <directory>.");
    return 2;
}

var port = builder.Configuration.GetValue("port", 18765);
var app = PatrolHost.Build(builder, RouteCatalog.Load(routesDirectory), token, port, builder.Configuration["frontend-dir"]);
await app.RunAsync();
return 0;
