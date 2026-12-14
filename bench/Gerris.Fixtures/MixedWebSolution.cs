using System.Security.Cryptography;
using System.Text;

namespace Gerris.Fixtures;

/// <summary>
/// A realistic ASP.NET Core MVC + Razor Pages + Blazor components + Minimal API + class library + MSTest +
/// TypeScript/React/Vue client solution. Covers every V1 language family with plausible, buildable content.
/// </summary>
internal static class MixedWebSolution
{
    private static readonly string[] Entities = ["Product", "Order", "Customer", "Invoice", "Shipment", "Review"];

    public static IReadOnlyList<PlannedFile> Files()
    {
        var files = new List<(string Path, string Content)>
        {
            ("MixedWeb.slnx", Slnx()),
            ("MixedWeb.sln", Sln()),
            ("README.md", Readme()),
            (".editorconfig", "root = true\n\n[*]\nindent_style = space\nindent_size = 4\nend_of_line = lf\ninsert_final_newline = true\n\n[*.{json,yaml,yml,ts,tsx,js,jsx,vue,scss,css,less}]\nindent_size = 2\n"),
            (".gitignore", "bin/\nobj/\nnode_modules/\ndist/\n*.user\n"),
            ("Directory.Build.props", "<Project>\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n</Project>\n"),
            ("Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build\nWORKDIR /src\nCOPY . .\nRUN dotnet publish src/Web.Mvc/Web.Mvc.csproj -c Release -o /app\n\nFROM mcr.microsoft.com/dotnet/aspnet:10.0\nWORKDIR /app\nCOPY --from=build /app .\nEXPOSE 8080\nENTRYPOINT [\"dotnet\", \"Web.Mvc.dll\"]\n"),
            ("compose.yaml", "services:\n  web:\n    build: .\n    ports:\n      - \"8080:8080\"\n    environment:\n      ASPNETCORE_ENVIRONMENT: Development\n  api:\n    build:\n      context: .\n    command: [\"dotnet\", \"Web.Api.dll\"]\n"),
            (".env.example", "ASPNETCORE_ENVIRONMENT=Development\nCATALOG_PAGE_SIZE=25\n# API_TOKEN=replace-me\n"),
            ("src/Web.Mvc/Web.Mvc.csproj", WebProject("Web.Mvc")),
            ("src/Web.Mvc/Program.cs", MvcProgram()),
            ("src/Web.Mvc/appsettings.json", "{\n  \"Logging\": {\n    \"LogLevel\": {\n      \"Default\": \"Information\",\n      \"Microsoft.AspNetCore\": \"Warning\"\n    }\n  },\n  \"AllowedHosts\": \"*\",\n  \"Catalog\": {\n    \"PageSize\": 25\n  }\n}\n"),
            ("src/Web.Mvc/appsettings.Development.json", "{\n  \"Logging\": {\n    \"LogLevel\": {\n      \"Default\": \"Debug\"\n    }\n  }\n}\n"),
            ("src/Web.Mvc/Properties/launchSettings.json", LaunchSettings("Web.Mvc", 5080, 7080)),
            ("src/Web.Mvc/Controllers/HomeController.cs", HomeController()),
            ("src/Web.Mvc/Views/Home/Index.cshtml", "@{\n    ViewData[\"Title\"] = \"Home\";\n}\n<h1>@ViewData[\"Title\"]</h1>\n<p>Gerris mixed web fixture.</p>\n<component type=\"typeof(Web.Mvc.Components.Counter)\" render-mode=\"Static\" />\n"),
            ("src/Web.Mvc/Views/Shared/_Layout.cshtml", Layout()),
            ("src/Web.Mvc/Views/_ViewImports.cshtml", "@using Web.Mvc\n@using Lib.Core.Models\n@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers\n"),
            ("src/Web.Mvc/Views/_ViewStart.cshtml", "@{\n    Layout = \"_Layout\";\n}\n"),
            ("src/Web.Mvc/Pages/_ViewImports.cshtml", "@using Web.Mvc\n@namespace Web.Mvc.Pages\n@addTagHelper *, Microsoft.AspNetCore.Mvc.TagHelpers\n"),
            ("src/Web.Mvc/Pages/Privacy.cshtml", "@page\n@model PrivacyModel\n@{\n    ViewData[\"Title\"] = \"Privacy\";\n}\n<h1>@ViewData[\"Title\"]</h1>\n<p>Generated at request @Model.RequestNumber.</p>\n"),
            ("src/Web.Mvc/Pages/Privacy.cshtml.cs", "using Microsoft.AspNetCore.Mvc.RazorPages;\n\nnamespace Web.Mvc.Pages;\n\npublic class PrivacyModel : PageModel\n{\n    private static int _requests;\n\n    public int RequestNumber { get; private set; }\n\n    public void OnGet()\n    {\n        RequestNumber = Interlocked.Increment(ref _requests);\n    }\n}\n"),
            ("src/Web.Mvc/Components/_Imports.razor", "@using Microsoft.AspNetCore.Components\n@using Microsoft.AspNetCore.Components.Web\n@using Lib.Core.Models\n@using Lib.Core.Services\n"),
            ("src/Web.Mvc/Components/Counter.razor", "<p role=\"status\">Current count: @currentCount</p>\n<button class=\"btn\" @onclick=\"IncrementCount\">Click me</button>\n\n@code {\n    private int currentCount;\n\n    [Parameter]\n    public int Step { get; set; } = 1;\n\n    private void IncrementCount()\n    {\n        currentCount += Step;\n    }\n}\n"),
            ("src/Web.Mvc/wwwroot/index.html", "<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n  <meta charset=\"utf-8\">\n  <title>Gerris fixture</title>\n  <link rel=\"stylesheet\" href=\"css/site.css\">\n  <style>\n    body { margin: 0; }\n  </style>\n</head>\n<body>\n  <main id=\"app\"></main>\n  <script src=\"js/site.js\"></script>\n  <script>\n    window.gerris = { ready: true };\n  </script>\n</body>\n</html>\n"),
            ("src/Web.Mvc/wwwroot/css/site.css", ":root {\n  --accent: #2a7ab0;\n}\n\nbody {\n  font-family: system-ui, sans-serif;\n  color: #1d1d1f;\n}\n\n.btn {\n  background: var(--accent);\n  border-radius: 4px;\n}\n"),
            ("src/Web.Mvc/wwwroot/css/site.scss", "$accent: #2a7ab0;\n$radius: 4px;\n\n@mixin card($padding) {\n  padding: $padding;\n  border-radius: $radius;\n}\n\n.card {\n  @include card(12px);\n  .title {\n    color: darken($accent, 10%);\n  }\n}\n"),
            ("src/Web.Mvc/wwwroot/css/theme.less", "@accent: #2a7ab0;\n@radius: 4px;\n\n.rounded(@r: @radius) {\n  border-radius: @r;\n}\n\n.panel {\n  .rounded();\n  border: 1px solid lighten(@accent, 20%);\n}\n"),
            ("src/Web.Mvc/wwwroot/css/legacy.sass", "$accent: #2a7ab0\n\n.legacy\n  color: $accent\n  .nested\n    margin: 0\n"),
            ("src/Web.Mvc/wwwroot/js/site.js", "'use strict';\n\nfunction formatPrice(value, currency = 'USD') {\n  return new Intl.NumberFormat('en-US', { style: 'currency', currency }).format(value);\n}\n\ndocument.addEventListener('DOMContentLoaded', () => {\n  const app = document.getElementById('app');\n  if (app) {\n    app.textContent = formatPrice(42);\n  }\n});\n"),
            ("src/Web.Api/Web.Api.csproj", WebProject("Web.Api")),
            ("src/Web.Api/Program.cs", ApiProgram()),
            ("src/Web.Api/Properties/launchSettings.json", LaunchSettings("Web.Api", 5090, 7090)),
            ("src/Lib.Core/Lib.Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n</Project>\n"),
            ("src/Lib.Core/Data/schema.sql", Schema()),
            ("tests/Lib.Core.Tests/Lib.Core.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <PackageReference Include=\"MSTest\" Version=\"4.5.3\" />\n  </ItemGroup>\n  <ItemGroup>\n    <ProjectReference Include=\"..\\..\\src\\Lib.Core\\Lib.Core.csproj\" />\n  </ItemGroup>\n</Project>\n"),
            ("tests/Lib.Core.Tests/ServiceTests.cs", ServiceTests()),
            ("client/package.json", "{\n  \"name\": \"mixedweb-client\",\n  \"version\": \"1.0.0\",\n  \"private\": true,\n  \"type\": \"module\",\n  \"scripts\": {\n    \"build\": \"tsc -p .\",\n    \"test\": \"node --test\"\n  },\n  \"devDependencies\": {\n    \"typescript\": \"^5.9.0\"\n  }\n}\n"),
            ("client/tsconfig.json", "{\n  // JSONC: comments are allowed here\n  \"compilerOptions\": {\n    \"target\": \"ES2022\",\n    \"module\": \"ESNext\",\n    \"jsx\": \"react-jsx\",\n    \"strict\": true,\n    \"outDir\": \"dist\",\n    \"sourceMap\": true\n  },\n  \"include\": [\"src\"]\n}\n"),
            ("client/src/main.ts", ClientMain()),
            ("client/src/components/App.tsx", "import { Button } from './Button.jsx';\nimport { listProducts } from '../api/product';\n\nexport interface AppProps {\n  title: string;\n}\n\nexport function App({ title }: AppProps) {\n  const items = listProducts();\n  return (\n    <section>\n      <h1>{title}</h1>\n      <ul>{items.map(item => <li key={item.id}>{item.name}</li>)}</ul>\n      <Button label=\"Refresh\" />\n    </section>\n  );\n}\n"),
            ("client/src/components/Button.jsx", "export function Button({ label, onClick }) {\n  return (\n    <button className=\"btn\" onClick={onClick}>\n      {label}\n    </button>\n  );\n}\n"),
            ("client/src/components/Widget.vue", "<template>\n  <div class=\"widget\">\n    <h2>{{ title }}</h2>\n    <button @click=\"count++\">Clicked {{ count }} times</button>\n  </div>\n</template>\n\n<script setup lang=\"ts\">\nimport { ref } from 'vue';\n\ndefineProps<{ title: string }>();\nconst count = ref(0);\n</script>\n\n<style scoped>\n.widget {\n  border: 1px solid #ccc;\n}\n</style>\n"),
            ("client/src/styles/app.scss", "@use 'sass:math';\n\n$gap: 8px;\n\n.layout {\n  display: grid;\n  gap: math.div($gap, 2);\n}\n"),
            ("scripts/build.ps1", "param(\n    [string]$Configuration = 'Release'\n)\n\n$ErrorActionPreference = 'Stop'\nWrite-Host \"Building MixedWeb ($Configuration)\"\ndotnet build MixedWeb.slnx -c $Configuration\nif ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }\n"),
            ("scripts/build.sh", "#!/usr/bin/env bash\nset -euo pipefail\nconfiguration=\"${1:-Release}\"\necho \"Building MixedWeb ($configuration)\"\ndotnet build MixedWeb.slnx -c \"$configuration\"\n"),
            ("tools/report.py", "\"\"\"Summarise catalog prices from the fixture database export.\"\"\"\n\nimport json\nimport sys\n\n\ndef summarize(rows):\n    total = sum(row[\"price\"] for row in rows)\n    return {\"count\": len(rows), \"total\": total}\n\n\nif __name__ == \"__main__\":\n    data = json.load(sys.stdin)\n    print(summarize(data))\n"),
            ("config/settings.toml", "[catalog]\npage_size = 25\ncurrency = \"USD\"\n\n[features]\nreviews = true\nshipments = false\n"),
            ("config/app.ini", "[server]\nhost = localhost\nport = 5080\n\n[logging]\nlevel = info\n"),
            ("config/catalog.xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<catalog xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\n  <product id=\"1\" name=\"Strider\" price=\"9.99\" />\n  <product id=\"2\" name=\"Ripple\" price=\"4.50\" />\n</catalog>\n"),
            ("config/catalog.xslt", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<xsl:stylesheet version=\"1.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\">\n  <xsl:template match=\"/catalog\">\n    <ul>\n      <xsl:for-each select=\"product\">\n        <li><xsl:value-of select=\"@name\" /></li>\n      </xsl:for-each>\n    </ul>\n  </xsl:template>\n</xsl:stylesheet>\n"),
            ("config/settings.schema.json", "{\n  \"$schema\": \"https://json-schema.org/draft/2020-12/schema\",\n  \"type\": \"object\",\n  \"properties\": {\n    \"pageSize\": { \"type\": \"integer\", \"minimum\": 1 },\n    \"currency\": { \"type\": \"string\", \"enum\": [\"USD\", \"EUR\"] }\n  },\n  \"required\": [\"pageSize\"]\n}\n"),
            ("docs/notes.txt", "Plain text notes for the Gerris mixed web fixture.\nNo language server should start for this file.\n"),
            ("docs/unicode.md", "# Unicode coverage\n\n- Emoji: 🪲 water strider stand-in, 👩‍💻 ZWJ sequence\n- Combining marks: e\u0301 (e + U+0301), n\u0303\n- CJK: 水黽 (water strider), 日本語のテキスト\n- RTL: שלום\n\n```csharp\nvar name = \"café\";\n```\n"),
        };

        foreach (var entity in Entities)
        {
            var plural = entity + "s";
            files.Add(($"src/Lib.Core/Models/{entity}.cs", Model(entity)));
            files.Add(($"src/Lib.Core/Services/{entity}Service.cs", Service(entity)));
            files.Add(($"src/Web.Mvc/Controllers/{plural}Controller.cs", Controller(entity)));
            files.Add(($"src/Web.Mvc/Views/{plural}/Index.cshtml", View(entity)));
            files.Add(($"src/Web.Mvc/Components/{entity}List.razor", Component(entity)));
            files.Add(($"src/Web.Api/Endpoints/{entity}Endpoints.cs", Endpoints(entity)));
            files.Add(($"client/src/api/{entity.ToLowerInvariant()}.ts", ClientApi(entity)));
        }

        return files
            .Select(f => new PlannedFile(f.Path, s => FixturePlans.WriteUtf8(s, f.Content)))
            .ToList();
    }

    private static string ProjectGuid(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("gerris-fixture:" + name));
        return new Guid(hash).ToString("D").ToUpperInvariant();
    }

    private static string Slnx() => """
        <Solution>
          <Folder Name="/src/">
            <Project Path="src/Lib.Core/Lib.Core.csproj" />
            <Project Path="src/Web.Api/Web.Api.csproj" />
            <Project Path="src/Web.Mvc/Web.Mvc.csproj" />
          </Folder>
          <Folder Name="/tests/">
            <Project Path="tests/Lib.Core.Tests/Lib.Core.Tests.csproj" />
          </Folder>
        </Solution>

        """;

    private static string Sln()
    {
        const string csharp = "FAE04EC0-301F-11D3-BF4B-00C04F79EFBC";
        string[] projects = ["src/Lib.Core/Lib.Core.csproj", "src/Web.Api/Web.Api.csproj", "src/Web.Mvc/Web.Mvc.csproj", "tests/Lib.Core.Tests/Lib.Core.Tests.csproj"];
        var sb = new StringBuilder();
        sb.Append("\nMicrosoft Visual Studio Solution File, Format Version 12.00\n# Visual Studio Version 17\n");
        foreach (var project in projects)
        {
            var name = Path.GetFileNameWithoutExtension(project);
            sb.Append($"Project(\"{{{csharp}}}\") = \"{name}\", \"{project.Replace('/', '\\')}\", \"{{{ProjectGuid(name)}}}\"\nEndProject\n");
        }

        sb.Append("Global\n\tGlobalSection(SolutionConfigurationPlatforms) = preSolution\n\t\tDebug|Any CPU = Debug|Any CPU\n\t\tRelease|Any CPU = Release|Any CPU\n\tEndGlobalSection\n");
        sb.Append("\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\n");
        foreach (var project in projects)
        {
            var guid = ProjectGuid(Path.GetFileNameWithoutExtension(project));
            foreach (var config in new[] { "Debug", "Release" })
            {
                sb.Append($"\t\t{{{guid}}}.{config}|Any CPU.ActiveCfg = {config}|Any CPU\n\t\t{{{guid}}}.{config}|Any CPU.Build.0 = {config}|Any CPU\n");
            }
        }

        sb.Append("\tEndGlobalSection\nEndGlobal\n");
        return sb.ToString();
    }

    private static string Readme() => """
        # MixedWeb fixture

        Generated by `Gerris.Fixtures` (G-002). Deterministic: regenerate instead of editing.

        | Project | Kind |
        |---|---|
        | `src/Web.Mvc` | MVC + Razor Pages + Razor components |
        | `src/Web.Api` | Minimal API |
        | `src/Lib.Core` | Class library |
        | `tests/Lib.Core.Tests` | MSTest |
        | `client` | TypeScript, TSX, JSX, Vue, SCSS |

        See [the API](src/Web.Api/Program.cs) for endpoints.

        """;

    private static string WebProject(string name) => $"""
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <RootNamespace>{name}</RootNamespace>
          </PropertyGroup>
          <ItemGroup>
            <ProjectReference Include="..\Lib.Core\Lib.Core.csproj" />
          </ItemGroup>
        </Project>

        """;

    private static string LaunchSettings(string name, int httpPort, int httpsPort) => $$"""
        {
          "$schema": "https://json.schemastore.org/launchsettings.json",
          "profiles": {
            "http": {
              "commandName": "Project",
              "launchBrowser": true,
              "applicationUrl": "http://localhost:{{httpPort}}",
              "environmentVariables": {
                "ASPNETCORE_ENVIRONMENT": "Development"
              }
            },
            "https": {
              "commandName": "Project",
              "launchBrowser": true,
              "applicationUrl": "https://localhost:{{httpsPort}};http://localhost:{{httpPort}}",
              "environmentVariables": {
                "ASPNETCORE_ENVIRONMENT": "Development"
              }
            },
            "{{name}} (args)": {
              "commandName": "Project",
              "commandLineArgs": "--seed 42 --name \"with space\"",
              "applicationUrl": "http://localhost:{{httpPort + 1}}"
            }
          }
        }

        """;

    private static string MvcProgram()
    {
        var registrations = string.Join("\n", Entities.Select(e => $"builder.Services.AddSingleton<{e}Service>();"));
        return $$"""
            using Lib.Core.Services;

            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddControllersWithViews();
            builder.Services.AddRazorPages();
            {{registrations}}

            var app = builder.Build();
            app.UseStaticFiles();
            app.UseRouting();
            app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
            app.MapRazorPages();
            app.Run();

            """;
    }

    private static string ApiProgram()
    {
        var registrations = string.Join("\n", Entities.Select(e => $"builder.Services.AddSingleton<{e}Service>();"));
        var maps = string.Join("\n", Entities.Select(e => $"app.Map{e}Endpoints();"));
        return $$"""
            using Lib.Core.Services;
            using Web.Api.Endpoints;

            var builder = WebApplication.CreateBuilder(args);
            {{registrations}}

            var app = builder.Build();
            app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
            {{maps}}
            app.Run();

            """;
    }

    private static string HomeController() => """
        using Microsoft.AspNetCore.Mvc;

        namespace Web.Mvc.Controllers;

        public class HomeController : Controller
        {
            public IActionResult Index() => View();
        }

        """;

    private static string Layout() => """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <title>@ViewData["Title"] - MixedWeb</title>
            <link rel="stylesheet" href="~/css/site.css" />
        </head>
        <body>
            <nav>
                <a asp-controller="Home" asp-action="Index">Home</a>
                <a asp-page="/Privacy">Privacy</a>
            </nav>
            <main>@RenderBody()</main>
            <script src="~/js/site.js"></script>
        </body>
        </html>

        """;

    private static string Model(string entity) => $$"""
        namespace Lib.Core.Models;

        /// <summary>{{entity}} record used across MVC, API and tests.</summary>
        public sealed record {{entity}}(int Id, string Name, decimal Amount)
        {
            public bool IsLarge => Amount > 100m;
        }

        """;

    private static string Service(string entity) => $$"""
        using Lib.Core.Models;

        namespace Lib.Core.Services;

        public sealed class {{entity}}Service
        {
            private readonly List<{{entity}}> _items =
            [
                new(1, "{{entity}} one", 10m),
                new(2, "{{entity}} two", 250m),
                new(3, "{{entity}} three", 99.5m),
            ];

            public IReadOnlyList<{{entity}}> List() => _items;

            public {{entity}}? Find(int id) => _items.FirstOrDefault(item => item.Id == id);

            public {{entity}} Add(string name, decimal amount)
            {
                var item = new {{entity}}(_items.Count + 1, name, amount);
                _items.Add(item);
                return item;
            }

            public decimal Total() => _items.Sum(item => item.Amount);
        }

        """;

    private static string Controller(string entity) => $$"""
        using Lib.Core.Services;
        using Microsoft.AspNetCore.Mvc;

        namespace Web.Mvc.Controllers;

        public class {{entity}}sController({{entity}}Service service) : Controller
        {
            public IActionResult Index() => View(service.List());

            public IActionResult Details(int id)
            {
                var item = service.Find(id);
                return item is null ? NotFound() : View(item);
            }
        }

        """;

    private static string View(string entity) => $$"""
        @model IReadOnlyList<{{entity}}>
        @{
            ViewData["Title"] = "{{entity}}s";
        }
        <h1>@ViewData["Title"]</h1>
        <table class="table">
            @foreach (var item in Model)
            {
                <tr class="@(item.IsLarge ? "large" : "")">
                    <td>@item.Id</td>
                    <td>@item.Name</td>
                    <td>@item.Amount.ToString("C")</td>
                </tr>
            }
        </table>

        """;

    private static string Component(string entity) => $$"""
        @inject {{entity}}Service Service

        <h3>{{entity}}s (@Service.List().Count)</h3>
        <ul>
            @foreach (var item in Service.List())
            {
                <li @key="item.Id">@item.Name</li>
            }
        </ul>
        <Counter Step="2" />

        @code {
            [Parameter]
            public string? Filter { get; set; }
        }

        """;

    private static string Endpoints(string entity) => $$"""
        using Lib.Core.Services;

        namespace Web.Api.Endpoints;

        public static class {{entity}}Endpoints
        {
            public static void Map{{entity}}Endpoints(this WebApplication app)
            {
                app.MapGet("/api/{{entity.ToLowerInvariant()}}s", ({{entity}}Service service) => service.List());
                app.MapGet("/api/{{entity.ToLowerInvariant()}}s/{id:int}", ({{entity}}Service service, int id) =>
                    service.Find(id) is { } item ? Results.Ok(item) : Results.NotFound());
            }
        }

        """;

    private static string Schema()
    {
        var sb = new StringBuilder("-- Gerris fixture schema (no database connection required)\n");
        foreach (var entity in Entities)
        {
            sb.Append($"CREATE TABLE {entity.ToLowerInvariant()}s (\n    id INTEGER PRIMARY KEY,\n    name VARCHAR(200) NOT NULL,\n    amount DECIMAL(10, 2) NOT NULL DEFAULT 0\n);\n\n");
        }

        sb.Append("SELECT name, amount FROM products WHERE amount > 100 ORDER BY amount DESC;\n");
        return sb.ToString();
    }

    private static string ServiceTests()
    {
        var sb = new StringBuilder("using Lib.Core.Services;\n\nnamespace Lib.Core.Tests;\n\n[TestClass]\npublic sealed class ServiceTests\n{\n");
        foreach (var entity in Entities)
        {
            sb.Append($$"""
                    [TestMethod]
                    public void {{entity}}Service_Add_IncreasesTotal()
                    {
                        var service = new {{entity}}Service();
                        var before = service.Total();
                        service.Add("extra", 5m);
                        Assert.AreEqual(before + 5m, service.Total());
                    }


                """);
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    private static string ClientMain() => """
        import { App } from './components/App';
        import { listProducts } from './api/product';

        const products = listProducts();
        console.log(`Loaded ${products.length} products`, App.name);

        """;

    private static string ClientApi(string entity) => $$"""
        export interface {{entity}} {
          id: number;
          name: string;
          amount: number;
        }

        const items: {{entity}}[] = [
          { id: 1, name: '{{entity}} one', amount: 10 },
          { id: 2, name: '{{entity}} two', amount: 250 },
        ];

        export function list{{entity}}s(): {{entity}}[] {
          return items.slice();
        }

        export function find{{entity}}(id: number): {{entity}} | undefined {
          return items.find(item => item.id === id);
        }

        """;
}
