using System.Net;
using DraftLeague.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DraftLeague.Web.Tests;

/// <summary>The live sheet stand-in: whatever Sheet holds is what a pokédex sync reads.</summary>
public sealed class SheetFactory : DraftLeagueFactory
{
    public const string Header =
        "Dex,Tier,Pokemon,Raw (Showdown),HP,Atk,Def,SpA,SpD,Spe,Type I,Type II,Ability I,Ability II,Hidden Ability";

    private const string SheetUrl = "http://sheet.test/pokedex.csv";

    public string Sheet { get; set; } = Header;

    public static string Csv(params (int Dex, string Tier, string Name, string Sprite, int Hp)[] rows) =>
        string.Join("\n", rows.Select(r => $"{r.Dex},{r.Tier},{r.Name},{r.Sprite},{r.Hp},1,1,1,1,1,Normal,,Ability,,"))
            is var body ? $"{Header}\n{body}\n" : "";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration(cfg =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Pokedex:SheetCsvUrl"] = SheetUrl }));
        builder.ConfigureServices(services =>
            services.AddHttpClient<PokedexSync>().ConfigurePrimaryHttpMessageHandler(() => new SheetHandler(this)));
    }

    private sealed class SheetHandler(SheetFactory owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(owner.Sheet) });
    }
}
