using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace TradersPost.Contract.Tests;

// The code a reader copies out of the README and the documentation page must compile against this package. Every ```csharp block is
// compiled (the blocks are statements, or a type): the variables the text leaves to the reader (client, accountId, ...) are declared
// below. The README is found beside src/; the documentation pages (content/docs/developer-resources/sdks-csharp.md and public-api-streaming.md)
// when the repository has them, or at the path in SNIPPET_DOCS (a list separated by ';').
public class SnippetTests
{
    // What a snippet may use without declaring: the name and its type. A block that declares the name itself uses its own.
    private static readonly (string Type, string Name)[] Known =
    {
        ("TradersPost.TradersPostClient", "client"),
        ("string", "accountId"),
        ("string", "orderId"),
        ("string", "strategyId"),
        ("string", "subscriptionId"),
        ("string", "tradeId"),
        ("System.Net.Http.HttpClient", "httpClient"),
        ("Microsoft.Extensions.DependencyInjection.IServiceCollection", "services"),
        ("TradersPost.Model.CreateOrderInput", "order"),
        ("TradersPost.Streaming.StreamMessage", "message"),
        ("System.Threading.CancellationTokenSource", "cancellation"),
    };

    public static IEnumerable<object[]> Documents()
    {
        foreach (var path in Paths())
        {
            yield return new object[] { path };
        }
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public void EveryCsharpBlockOfTheDocumentCompiles(string path)
    {
        var blocks = Blocks(File.ReadAllText(path));
        Assert.NotEmpty(blocks);

        var source = Wrap(blocks);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest));
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator)
            .Select(file => (MetadataReference)MetadataReference.CreateFromFile(file));
        var compilation = CSharpCompilation.Create(
            "Snippets",
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Annotations));

        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic =>
            {
                var line = diagnostic.Location.GetLineSpan().StartLinePosition.Line;
                var text = tree.GetText().Lines[line].ToString().Trim();

                return diagnostic.Id + " " + diagnostic.GetMessage() + "\n      in: " + text;
            })
            .ToList();

        Assert.True(errors.Count == 0, Path.GetFileName(path) + " has a csharp block that does not compile:\n  " + string.Join("\n  ", errors));
    }

    [Fact]
    public void TheReadmeQuickStartIsTheExampleThatIsBuilt()
    {
        var readme = Paths().First(path => path.EndsWith("README.md", StringComparison.Ordinal));
        var example = Path.Combine(Path.GetDirectoryName(readme)!, "examples", "Quickstart", "Program.cs");
        var section = File.ReadAllText(readme).Replace("\r\n", "\n");
        section = section.Substring(section.IndexOf("\n## Quick start", StringComparison.Ordinal) + 1);
        var block = Regex.Match(section, "```csharp\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;

        Assert.Equal(File.ReadAllText(example).Replace("\r\n", "\n").Trim(), block.Trim());
    }

    private static List<string> Paths()
    {
        var found = new List<string>();
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "README.md")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        found.Add(Path.Combine(directory!.FullName, "README.md"));

        var extra = Environment.GetEnvironmentVariable("SNIPPET_DOCS");

        if (!string.IsNullOrEmpty(extra))
        {
            found.AddRange(extra.Split(';', StringSplitOptions.RemoveEmptyEntries));
        }
        else
        {
            for (var parent = directory; parent != null; parent = parent.Parent)
            {
                var pages = Path.Combine(parent.FullName, "content", "docs", "developer-resources");

                if (File.Exists(Path.Combine(pages, "sdks-csharp.md")))
                {
                    found.Add(Path.Combine(pages, "sdks-csharp.md"));
                    found.Add(Path.Combine(pages, "public-api-streaming.md"));

                    break;
                }
            }
        }

        return found.Distinct().ToList();
    }

    private static List<string> Blocks(string markdown) =>
        Regex.Matches(markdown.Replace("\r\n", "\n"), "```csharp\n(.*?)```", RegexOptions.Singleline).Select(match => match.Groups[1].Value).ToList();

    private static string Wrap(List<string> blocks)
    {
        var usings = new SortedSet<string>(StringComparer.Ordinal)
        {
            "using System;", "using System.Net.Http;", "using System.Collections.Generic;", "using System.Linq;", "using System.Threading;", "using System.Threading.Tasks;",
            "using TradersPost.Model;", "using NSubstitute;", "using Xunit;",
        };
        var types = new List<string>();
        var methods = new List<string>();
        var number = 0;

        foreach (var block in blocks)
        {
            var lines = block.Split('\n').ToList();
            var body = new List<string>();

            foreach (var line in lines)
            {
                if (Regex.IsMatch(line, @"^using [\w.]+;\s*$"))
                {
                    usings.Add(line.Trim());
                }
                else
                {
                    body.Add(line);
                }
            }

            var text = string.Join("\n", body);

            // A program ends with the types it uses (as a top-level Program.cs does): the statements before the first one are the snippet.
            var firstType = Regex.Match(text, @"^(public |internal )?(sealed |static )?(class|record|interface|enum) ", RegexOptions.Multiline);

            if (firstType.Success && firstType.Index > 0 && text.Substring(0, firstType.Index).Trim().Length > 0)
            {
                types.Add(text.Substring(firstType.Index));
                text = text.Substring(0, firstType.Index);
            }
            else if (firstType.Success && text.TrimStart().StartsWith(firstType.Value.TrimStart(), StringComparison.Ordinal))
            {
                types.Add(text);

                continue;
            }

            var declared = Known.Where(known => !Declares(text, known.Name)).Select(known => known.Type + " " + known.Name);
            methods.Add("    private static async Task Snippet" + (++number) + "(" + string.Join(", ", declared) + ")\n    {\n" + text + "\n    }\n");
        }

        return string.Join("\n", usings) + "\n#pragma warning disable CS0168, CS0219, CS1998, CS8321, CS0162\nnamespace Snippets\n{\n" + string.Join("\n", types) + "\npublic static class Docs\n{\n" + string.Join("\n", methods) + "}\n}\n";
    }

    private static bool Declares(string text, string name) =>
        Regex.IsMatch(text, @"(\bvar|\b[A-Z][\w.]*(<[^>]*>)?\??|\bstring|\bint|\bbool)\s+" + name + @"\b\s*(=|in\b|;|\)|,)");
}
