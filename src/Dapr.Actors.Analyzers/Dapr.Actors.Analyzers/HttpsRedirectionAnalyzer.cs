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

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Dapr.Actors.Analyzers;

/// <summary>
/// An analyzer for Dapr actors that validates that the HTTPS redirection middleware isn't used in applications that
/// register actors, as the Dapr sidecar calls the actor endpoints over HTTP.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HttpsRedirectionAnalyzer : DiagnosticAnalyzer
{
    internal static readonly DiagnosticDescriptor DiagnosticDescriptorHttpsRedirection = new(
        id: "DAPR1405",
        title: new LocalizableResourceString(nameof(Resources.DAPR1405Title), Resources.ResourceManager,
            typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.DAPR1405MessageFormat), Resources.ResourceManager,
            typeof(Resources)),
        category: "Usage",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    /// <summary>
    /// Returns a set of descriptors for the diagnostics that this analyzer is capable of producing.
    /// </summary>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(
        DiagnosticDescriptorHttpsRedirection);

    /// <summary>
    /// Called once at session start to register actions in the analysis context.
    /// </summary>
    /// <param name="context"></param>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeHttpsRedirection, SyntaxKind.InvocationExpression);
    }

    private static void AnalyzeHttpsRedirection(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;

        // Check the name first so that the semantic model is only queried for relevant invocations
        if (GetMethodName(invocation) != "UseHttpsRedirection" ||
            context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is not IMethodSymbol method ||
            method.ContainingType.ToDisplayString() != "Microsoft.AspNetCore.Builder.HttpsPolicyBuilderExtensions")
        {
            return;
        }

        // The middleware may have been deliberately kept away from the actor endpoints
        if (IsInPipelineBranch(invocation))
        {
            return;
        }

        if (SharedUtilities.FindInvocation(context, "AddActors") == null)
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptorHttpsRedirection, invocation.GetLocation()));
    }

    private static bool IsInPipelineBranch(InvocationExpressionSyntax invocation) =>
        invocation.Ancestors()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Any(lambda => lambda.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax outer } &&
                           GetMethodName(outer) is "UseWhen" or "MapWhen" or "Map");

    private static string? GetMethodName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.Text,
        MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.Text,
        _ => null
    };
}
