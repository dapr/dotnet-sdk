// ------------------------------------------------------------------------
//  Copyright 2026 The Dapr Authors
//  Licensed under the Apache License, Version 2.0 (the "License");
//  you may not use this file except in compliance with the License.
//  You may obtain a copy of the License at
//      http://www.apache.org/licenses/LICENSE-2.0
//  Unless required by applicable law or agreed to in writing, software
//  distributed under the License is distributed on an "AS IS" BASIS,
//  WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//  See the License for the specific language governing permissions and
//  limitations under the License.
//  ------------------------------------------------------------------------

using Dapr.Analyzers.Common;

namespace Dapr.Actors.Analyzers.Test;

public class HttpsRedirectionAnalyzerTests
{
    private const string ExpectedMessage =
        "Don't use UseHttpsRedirection with Dapr actors as it prevents the Dapr sidecar from reaching the actor endpoints";

    [Fact]
    public async Task ReportDiagnostic_WebApplication()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public static class Program
                                {
                                    public static void Main()
                                    {
                                        var builder = WebApplication.CreateBuilder();
                                        builder.Services.AddActors(options => { });
                                        var app = builder.Build();
                                        {|#0:app.UseHttpsRedirection()|};
                                        app.MapActorsHandlers();
                                    }
                                }
                                """;

        var expected = VerifyAnalyzer.Diagnostic(HttpsRedirectionAnalyzer.DiagnosticDescriptorHttpsRedirection)
            .WithLocation(0).WithMessage(ExpectedMessage);

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode, expected);
    }

    [Fact]
    public async Task ReportDiagnostic_InsideCondition()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public static class Program
                                {
                                    public static void Main(string[] args)
                                    {
                                        var builder = WebApplication.CreateBuilder();
                                        builder.Services.AddActors(options => { });
                                        var app = builder.Build();
                                        if (args.Length == 0)
                                        {
                                            {|#0:app.UseHttpsRedirection()|};
                                        }
                                        app.MapActorsHandlers();
                                    }
                                }
                                """;

        var expected = VerifyAnalyzer.Diagnostic(HttpsRedirectionAnalyzer.DiagnosticDescriptorHttpsRedirection)
            .WithLocation(0).WithMessage(ExpectedMessage);

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode, expected);
    }

    [Fact]
    public async Task ReportDiagnostic_StartupClass()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public class Startup
                                {
                                    public void ConfigureServices(IServiceCollection services)
                                    {
                                        services.AddActors(options => { });
                                    }

                                    public void Configure(IApplicationBuilder app)
                                    {
                                        app.UseRouting();
                                        {|#0:app.UseHttpsRedirection()|};
                                        app.UseEndpoints(endpoints => endpoints.MapActorsHandlers());
                                    }
                                }
                                """;

        var expected = VerifyAnalyzer.Diagnostic(HttpsRedirectionAnalyzer.DiagnosticDescriptorHttpsRedirection)
            .WithLocation(0).WithMessage(ExpectedMessage);

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode, expected);
    }

    [Fact]
    public async Task ReportNoDiagnostic_WithoutHttpsRedirection()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public static class Program
                                {
                                    public static void Main()
                                    {
                                        var builder = WebApplication.CreateBuilder();
                                        builder.Services.AddActors(options => { });
                                        var app = builder.Build();
                                        app.MapActorsHandlers();
                                    }
                                }
                                """;

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode);
    }

    [Fact]
    public async Task ReportNoDiagnostic_WithoutActors()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public static class Program
                                {
                                    public static void Main()
                                    {
                                        var builder = WebApplication.CreateBuilder();
                                        var app = builder.Build();
                                        app.UseHttpsRedirection();
                                    }
                                }
                                """;

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode);
    }

    [Fact]
    public async Task ReportNoDiagnostic_InsidePipelineBranch()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public static class Program
                                {
                                    public static void Main()
                                    {
                                        var builder = WebApplication.CreateBuilder();
                                        builder.Services.AddActors(options => { });
                                        var app = builder.Build();
                                        app.UseWhen(
                                            context => !context.Request.Path.StartsWithSegments("/actors"),
                                            branch => branch.UseHttpsRedirection());
                                        app.MapActorsHandlers();
                                    }
                                }
                                """;

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode);
    }

    [Fact]
    public async Task ReportNoDiagnostic_UnrelatedMethodWithSameName()
    {
        const string testCode = """
                                using Microsoft.AspNetCore.Builder;
                                using Microsoft.Extensions.DependencyInjection;
                                public static class Program
                                {
                                    public static void Main()
                                    {
                                        var builder = WebApplication.CreateBuilder();
                                        builder.Services.AddActors(options => { });
                                        var app = builder.Build();
                                        app.UseHttpsRedirection();
                                        app.MapActorsHandlers();
                                    }
                                }
                                public static class CustomExtensions
                                {
                                    public static void UseHttpsRedirection(this WebApplication app) { }
                                }
                                """;

        var analyzer = new VerifyAnalyzer(Utilities.GetReferences());
        await analyzer.VerifyAnalyzerAsync<HttpsRedirectionAnalyzer>(testCode);
    }
}
