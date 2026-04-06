using System.Text;
using System.Text.RegularExpressions;

namespace WxAppUnpacker.Core;

public static class WxmlDecompiler
{
    private static readonly Regex XArrayRegex = new(@"var\s+x\s*=\s*\[([\s\S]*?)\];", RegexOptions.Compiled);
    private static readonly Regex PageMappingRegex = new(@"e_\s*\[\s*x\s*\[\s*(\d+)\s*\]\s*\]\s*=\s*\{\s*f\s*:\s*(m[\w$]+)\s*,", RegexOptions.Compiled);
    private static readonly Regex SimpleMemberExpressionRegex = new(
        @"^[A-Za-z_$][\w$]*(?:\.[A-Za-z_$][\w$]*|\[[^\]\r\n]+\])+$",
        RegexOptions.Compiled);

    public static async Task<ReconstructionStageResult> DecompileAsync(string pageFramePath, string outputDir)
    {
        var result = new ReconstructionStageResult("wxml");
        if (!File.Exists(pageFramePath))
        {
            return result;
        }

        result.TrackSourceArtifact(pageFramePath);

        var rawContent = await File.ReadAllTextAsync(pageFramePath);
        var script = JavaScriptParsing.ExtractScriptContent(rawContent);

        Dictionary<string, List<object?>> zGroups;
        try
        {
            zGroups = ExtractRestoredOps(script);
        }
        catch (Exception ex)
        {
            result.AddFailure(pageFramePath, null, $"Failed to decode WXML op arrays: {ex.Message}");
            return result;
        }

        var xValues = ExtractXArray(script);
        var mappings = ExtractPageMappings(script);
        if (mappings.Count == 0)
        {
            result.AddFailure(pageFramePath, null, "No page-frame render mappings were found.");
            return result;
        }

        foreach (var mapping in mappings)
        {
            if (mapping.Index < 0 || mapping.Index >= xValues.Count)
            {
                result.MarkIncomplete($"Skipped page-frame mapping with x[{mapping.Index}] outside the x[] table.");
                continue;
            }

            var sourcePath = JavaScriptParsing.NormalizeSourceFile(xValues[mapping.Index]);
            var outputPath = Path.Combine(outputDir, sourcePath.Replace('/', Path.DirectorySeparatorChar));

            try
            {
                var renderFunction = ExtractFunction(script, mapping.FunctionName);
                var document = AnalyzeRenderFunction(sourcePath, renderFunction, xValues, zGroups, result);
                if (document.Count == 0)
                {
                    result.MarkIncomplete($"No WXML nodes were recovered for '{sourcePath}'.");
                    continue;
                }

                var builder = new StringBuilder();
                for (var i = 0; i < document.Count; i++)
                {
                    builder.Append(RenderNode(document[i], 0));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                await File.WriteAllTextAsync(outputPath, builder.ToString());
                result.AddCreatedFile(outputPath);
            }
            catch (Exception ex)
            {
                result.AddFailure(pageFramePath, outputPath, $"Failed to reconstruct '{sourcePath}': {ex.Message}");
            }
        }

        if (result.CreatedFiles.Count == 0)
        {
            result.AddFailure(pageFramePath, null, "No .wxml files were reconstructed.");
        }

        if (!result.IsVerifiedComplete)
        {
            result.PreserveSourceArtifact(pageFramePath);
        }

        return result;
    }

    private static Dictionary<string, List<object?>> ExtractRestoredOps(string script)
    {
        var result = new Dictionary<string, List<object?>>(StringComparer.Ordinal);

        var searchIndex = 0;
        while (true)
        {
            var functionIndex = script.IndexOf("function gz$gwx_", searchIndex, StringComparison.Ordinal);
            if (functionIndex < 0)
            {
                break;
            }

            var nameStart = functionIndex + "function ".Length;
            var nameEnd = script.IndexOf('(', nameStart);
            var functionName = script[nameStart..nameEnd];
            var groupId = functionName["gz$gwx_".Length..];

            var bodyStart = script.IndexOf('{', nameEnd);
            var bodyEnd = JavaScriptParsing.FindMatching(script, bodyStart, '{', '}');
            if (bodyStart < 0 || bodyEnd < 0)
            {
                break;
            }

            var body = script[(bodyStart + 1)..bodyEnd];
            result[groupId] = RestoreOpsGroup(body);
            searchIndex = bodyEnd + 1;
        }

        return result;
    }

    private static List<object?> RestoreOpsGroup(string functionBody)
    {
        var ops = new List<object?>();
        var zResolver = new Func<string, object?>(identifier => identifier switch
        {
            "a" => 11L,
            "z" => ops,
            _ => throw new FormatException($"Unsupported identifier '{identifier}' in gz$gwx op array.")
        });

        var scanIndex = 0;
        while (true)
        {
            var zIndex = functionBody.IndexOf("Z(", scanIndex, StringComparison.Ordinal);
            if (zIndex < 0)
            {
                break;
            }

            if (IsPrecededByKeyword(functionBody, zIndex, "function"))
            {
                scanIndex = zIndex + 2;
                continue;
            }

            var openParen = zIndex + 1;
            var closeParen = JavaScriptParsing.FindMatching(functionBody, openParen, '(', ')');
            if (closeParen < 0)
            {
                throw new FormatException("Unbalanced Z(...) call inside gz$gwx function.");
            }

            var expression = functionBody[(openParen + 1)..closeParen];
            ops.Add(LooseJavaScriptValueParser.ParseValue(expression, zResolver));
            scanIndex = closeParen + 1;
        }
        return ops;
    }

    private static bool IsPrecededByKeyword(string text, int index, string keyword)
    {
        int cursor = index - 1;
        while (cursor >= 0 && char.IsWhiteSpace(text[cursor]))
        {
            cursor--;
        }

        int end = cursor;
        while (cursor >= 0 && (char.IsLetterOrDigit(text[cursor]) || text[cursor] is '_' or '$'))
        {
            cursor--;
        }

        return end >= cursor + 1 &&
               string.Equals(text[(cursor + 1)..(end + 1)], keyword, StringComparison.Ordinal);
    }

    private static List<string> ExtractXArray(string script)
    {
        var match = XArrayRegex.Match(script);
        if (!match.Success)
        {
            return new List<string>();
        }

        var values = new List<string>();
        var arrayText = match.Groups[1].Value;
        var index = 0;

        while (index < arrayText.Length)
        {
            index = JavaScriptParsing.SkipTrivia(arrayText, index);
            if (index >= arrayText.Length)
            {
                break;
            }

            if (arrayText[index] is '\'' or '"')
            {
                var cursor = index;
                values.Add(ReadQuotedString(arrayText, ref cursor));
                index = cursor;
                continue;
            }

            index++;
        }

        return values;
    }

    private static List<(int Index, string FunctionName)> ExtractPageMappings(string script)
    {
        var result = new List<(int Index, string FunctionName)>();
        foreach (Match match in PageMappingRegex.Matches(script))
        {
            result.Add((int.Parse(match.Groups[1].Value), match.Groups[2].Value));
        }

        return result;
    }

    private static RenderFunction ExtractFunction(string script, string functionName)
    {
        var marker = $"var {functionName}=function";
        var functionIndex = script.IndexOf(marker, StringComparison.Ordinal);
        if (functionIndex < 0)
        {
            marker = $"var {functionName} = function";
            functionIndex = script.IndexOf(marker, StringComparison.Ordinal);
        }

        if (functionIndex < 0)
        {
            throw new InvalidOperationException($"Render function '{functionName}' was not found.");
        }

        var paramsStart = script.IndexOf('(', functionIndex);
        var paramsEnd = JavaScriptParsing.FindMatching(script, paramsStart, '(', ')');
        var bodyStart = script.IndexOf('{', paramsEnd);
        var bodyEnd = JavaScriptParsing.FindMatching(script, bodyStart, '{', '}');

        if (paramsStart < 0 || paramsEnd < 0 || bodyStart < 0 || bodyEnd < 0)
        {
            throw new InvalidOperationException($"Render function '{functionName}' is malformed.");
        }

        var parameters = script[(paramsStart + 1)..paramsEnd]
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var body = script[(bodyStart + 1)..bodyEnd];

        return new RenderFunction(functionName, parameters, body);
    }

    private static List<WxmlNode> AnalyzeRenderFunction(
        string sourcePath,
        RenderFunction renderFunction,
        IReadOnlyList<string> xValues,
        IReadOnlyDictionary<string, List<object?>> zGroups,
        ReconstructionStageResult result)
    {
        var statements = ParseStatements(renderFunction.Body);
        var returnStatement = statements.OfType<ReturnStatement>().LastOrDefault()
            ?? throw new InvalidOperationException($"Render function '{renderFunction.Name}' does not return a root variable.");

        var root = WxmlNode.CreateBlock();
        var context = new AnalysisContext(sourcePath, xValues, zGroups, result);
        var rootBindings = new Dictionary<string, WxmlNode>(StringComparer.Ordinal)
        {
            [returnStatement.VariableName] = root
        };

        AnalyzeStatements(statements, context, rootBindings);
        return root.Children;
    }

    private static void AnalyzeStatements(
        IEnumerable<RenderStatement> statements,
        AnalysisContext context,
        IDictionary<string, WxmlNode> shadowBindings)
    {
        foreach (var statement in statements)
        {
            switch (statement)
            {
                case VariableStatement variableStatement:
                    AnalyzeVariable(variableStatement, context, shadowBindings);
                    break;

                case FunctionStatement functionStatement:
                    context.GeneratorFunctions[functionStatement.Name] = ParseInlineFunction(functionStatement.Name, functionStatement.FunctionText);
                    break;

                case RawExpressionStatement expressionStatement:
                    AnalyzeExpression(expressionStatement.ExpressionText, context, shadowBindings);
                    break;

                case IfStatementNode ifStatement:
                    AnalyzeIf(ifStatement, context, shadowBindings);
                    break;
            }
        }
    }

    private static void AnalyzeVariable(VariableStatement statement, AnalysisContext context, IDictionary<string, WxmlNode> shadowBindings)
    {
        var expression = statement.ExpressionText.Trim();

        if (expression.StartsWith("gz$gwx_", StringComparison.Ordinal))
        {
            context.CurrentZGroup = ExtractGroupId(expression);
            return;
        }

        if (TryMatchCall(expression, "_n", out var arguments))
        {
            context.NamedNodes[statement.VariableName] = WxmlNode.CreateElement(ParseStringArgument(arguments[0]));
            return;
        }

        if (TryMatchCall(expression, "_v", out _))
        {
            context.NamedNodes[statement.VariableName] = WxmlNode.CreateBlock();
            return;
        }

        if (TryMatchCall(expression, "_o", out arguments))
        {
            context.NamedNodes[statement.VariableName] = WxmlNode.CreateText(context.ResolveTextExpression(context.CurrentZGroup, ParseIntegerArgument(arguments[0])));
            return;
        }

        if (TryMatchCall(expression, "_oz", out arguments))
        {
            context.NamedNodes[statement.VariableName] = WxmlNode.CreateText(context.ResolveTextExpression(context.CurrentZGroup, ParseIntegerArgument(arguments[1])));
            return;
        }

        if (TryMatchCall(expression, "_m", out arguments))
        {
            context.NamedNodes[statement.VariableName] = BuildElementFromAttributeArray(context, arguments, false);
            return;
        }

        if (TryMatchCall(expression, "_mz", out arguments))
        {
            context.NamedNodes[statement.VariableName] = BuildElementFromAttributeArray(context, arguments, true);
            return;
        }

        if (expression.StartsWith("function", StringComparison.Ordinal))
        {
            var renderFunction = ParseInlineFunction(statement.VariableName, expression);
            context.GeneratorFunctions[statement.VariableName] = renderFunction;
            return;
        }

        if (expression.StartsWith("_gd(", StringComparison.Ordinal))
        {
            context.Result.MarkIncomplete($"Template calls in '{context.SourcePath}' are not fully reconstructed yet.");
        }
    }

    private static RenderFunction ParseInlineFunction(string variableName, string expression)
    {
        var paramsStart = expression.IndexOf('(');
        var paramsEnd = JavaScriptParsing.FindMatching(expression, paramsStart, '(', ')');
        var bodyStart = expression.IndexOf('{', paramsEnd);
        var bodyEnd = JavaScriptParsing.FindMatching(expression, bodyStart, '{', '}');

        var parameters = expression[(paramsStart + 1)..paramsEnd]
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var body = expression[(bodyStart + 1)..bodyEnd];

        return new RenderFunction(variableName, parameters, body);
    }

    private static void AnalyzeExpression(string expressionText, AnalysisContext context, IDictionary<string, WxmlNode> shadowBindings)
    {
        var expression = expressionText.Trim();

        if (expression.EndsWith(".wxVkey=1", StringComparison.Ordinal) ||
            expression.Contains(".wxVkey=", StringComparison.Ordinal) ||
            expression.Contains(".wxXCkey=", StringComparison.Ordinal))
        {
            return;
        }

        if (TryMatchCall(expression, "_rz", out var arguments))
        {
            var node = context.ResolveNode(arguments[1], shadowBindings);
            if (node is not null)
            {
                string attributeName = ParseStringArgument(arguments[2]);
                node.Attributes[attributeName] = context.ResolveAttributeExpression(attributeName, context.CurrentZGroup, ParseIntegerArgument(arguments[3]));
            }

            return;
        }

        if (TryMatchCall(expression, "_r", out arguments))
        {
            var node = context.ResolveNode(arguments[0], shadowBindings);
            if (node is not null)
            {
                string attributeName = ParseStringArgument(arguments[1]);
                node.Attributes[attributeName] = context.ResolveAttributeExpression(attributeName, context.CurrentZGroup, ParseIntegerArgument(arguments[2]));
            }

            return;
        }

        if (TryMatchCall(expression, "_", out arguments))
        {
            var parent = context.ResolveNode(arguments[0], shadowBindings);
            var child = context.ResolveNode(arguments[1], shadowBindings);
            if (parent is not null && child is not null)
            {
                parent.Children.Add(child);
            }

            return;
        }

        if (TryMatchCall(expression, "_2z", out arguments))
        {
            AnalyzeLoop(context, shadowBindings, arguments, true);
            return;
        }

        if (TryMatchCall(expression, "_2", out arguments))
        {
            AnalyzeLoop(context, shadowBindings, arguments, false);
            return;
        }

        if (TryMatchCall(expression, "_ic", out arguments))
        {
            var target = arguments.Count > 5 ? context.ResolveNode(arguments[5], shadowBindings) : null;
            if (target is not null)
            {
                var includePath = ResolvePathArgument(arguments[0], context.Paths);
                var includeNode = WxmlNode.CreateElement("include");
                includeNode.Attributes["src"] = includePath;
                target.Children.Add(includeNode);
            }

            return;
        }

        if (TryMatchCall(expression, "_ai", out arguments))
        {
            var target = shadowBindings.Values.FirstOrDefault();
            if (target is not null)
            {
                var importNode = WxmlNode.CreateElement("import");
                importNode.Attributes["src"] = ResolvePathArgument(arguments[1], context.Paths);
                target.Children.Add(importNode);
            }

            return;
        }

        if (expression.StartsWith("_gd(", StringComparison.Ordinal))
        {
            context.Result.MarkIncomplete($"Template calls in '{context.SourcePath}' are not fully reconstructed yet.");
        }
    }

    private static void AnalyzeLoop(
        AnalysisContext context,
        IDictionary<string, WxmlNode> shadowBindings,
        IReadOnlyList<string> arguments,
        bool usesScopedOps)
    {
        var generatorName = arguments[usesScopedOps ? 2 : 1];
        var parentName = arguments[usesScopedOps ? 6 : 5];
        var itemName = ParseStringArgument(arguments[usesScopedOps ? 7 : 6]);
        var indexName = ParseStringArgument(arguments[usesScopedOps ? 8 : 7]);
        var keyName = ParseStringArgument(arguments[usesScopedOps ? 9 : 8]);
        var opIndex = ParseIntegerArgument(arguments[usesScopedOps ? 1 : 0]);

        var parent = context.ResolveNode(parentName, shadowBindings);
        if (parent is null)
        {
            return;
        }

        parent.Attributes["wx:for"] = context.ResolveBindingExpression(context.CurrentZGroup, opIndex);

        if (!string.Equals(itemName, "item", StringComparison.Ordinal))
        {
            parent.Attributes["wx:for-item"] = itemName;
        }

        if (!string.Equals(indexName, "index", StringComparison.Ordinal))
        {
            parent.Attributes["wx:for-index"] = indexName;
        }

        if (!string.IsNullOrEmpty(keyName) && !string.Equals(keyName, "index", StringComparison.Ordinal))
        {
            parent.Attributes["wx:key"] = keyName;
        }

        if (!context.GeneratorFunctions.TryGetValue(generatorName, out var generator))
        {
            context.Result.MarkIncomplete($"Loop generator '{generatorName}' was not found for '{context.SourcePath}'.");
            return;
        }

        var generatorStatements = ParseStatements(generator.Body);
        var returnVariable = generatorStatements.OfType<ReturnStatement>().LastOrDefault()?.VariableName;
        if (string.IsNullOrEmpty(returnVariable))
        {
            context.Result.MarkIncomplete($"Loop generator '{generatorName}' did not return a parent node.");
            return;
        }

        var nestedBindings = new Dictionary<string, WxmlNode>(shadowBindings, StringComparer.Ordinal)
        {
            [returnVariable] = parent
        };

        AnalyzeStatements(generatorStatements, context, nestedBindings);
    }

    private static void AnalyzeIf(IfStatementNode ifStatement, AnalysisContext context, IDictionary<string, WxmlNode> shadowBindings)
    {
        if (!TryResolveConditionalExpression(ifStatement.ConditionText, context, out var condition))
        {
            context.Result.MarkIncomplete($"Unsupported conditional expression in '{context.SourcePath}': {ifStatement.ConditionText}");
            return;
        }

        var parentVariable = FindBranchParent(ifStatement.Consequent);
        if (string.IsNullOrEmpty(parentVariable))
        {
            context.Result.MarkIncomplete($"Unable to determine wx:if target in '{context.SourcePath}'.");
            return;
        }

        var parentNode = context.ResolveNode(parentVariable, shadowBindings);
        if (parentNode is null)
        {
            context.Result.MarkIncomplete($"wx:if target '{parentVariable}' was not found in '{context.SourcePath}'.");
            return;
        }

        var ifNode = WxmlNode.CreateBlock();
        ifNode.Attributes["wx:if"] = condition;
        parentNode.Children.Add(ifNode);

        var consequentBindings = new Dictionary<string, WxmlNode>(shadowBindings, StringComparer.Ordinal)
        {
            [parentVariable] = ifNode
        };
        AnalyzeStatements(ifStatement.Consequent, context, consequentBindings);

        var alternate = ifStatement;
        while (alternate.ElseIf is not null)
        {
            alternate = alternate.ElseIf;
            if (!TryResolveConditionalExpression(alternate.ConditionText, context, out var elseIfCondition))
            {
                context.Result.MarkIncomplete($"Unsupported wx:elif expression in '{context.SourcePath}'.");
                break;
            }

            var elseIfNode = WxmlNode.CreateBlock();
            elseIfNode.Attributes["wx:elif"] = elseIfCondition;
            parentNode.Children.Add(elseIfNode);

            var elseIfBindings = new Dictionary<string, WxmlNode>(shadowBindings, StringComparer.Ordinal)
            {
                [parentVariable] = elseIfNode
            };
            AnalyzeStatements(alternate.Consequent, context, elseIfBindings);
        }

        if (alternate.Alternate is not null)
        {
            var elseNode = WxmlNode.CreateBlock();
            elseNode.Attributes["wx:else"] = null;
            parentNode.Children.Add(elseNode);

            var alternateBindings = new Dictionary<string, WxmlNode>(shadowBindings, StringComparer.Ordinal)
            {
                [parentVariable] = elseNode
            };
            AnalyzeStatements(alternate.Alternate, context, alternateBindings);
        }
    }

    private static bool TryResolveConditionalExpression(string conditionText, AnalysisContext context, out string resolved)
    {
        resolved = string.Empty;

        List<string> arguments;
        if (!TryMatchCall(conditionText, "_oz", out arguments) && !TryMatchCall(conditionText, "_o", out arguments))
        {
            return false;
        }

        var index = ParseIntegerArgument(arguments.Count == 5 ? arguments[1] : arguments[0]);
        resolved = context.ResolveBindingExpression(context.CurrentZGroup, index);
        return true;
    }

    private static string? FindBranchParent(IEnumerable<RenderStatement> statements)
    {
        foreach (var statement in statements)
        {
            if (statement is RawExpressionStatement raw &&
                Regex.Match(raw.ExpressionText, @"^\s*(\w+)\.wxVkey\s*=").Success)
            {
                return Regex.Match(raw.ExpressionText, @"^\s*(\w+)\.wxVkey\s*=").Groups[1].Value;
            }
        }

        return null;
    }

    private static WxmlNode BuildElementFromAttributeArray(AnalysisContext context, IReadOnlyList<string> arguments, bool usesScopedOps)
    {
        var tag = ParseStringArgument(arguments[usesScopedOps ? 1 : 0]);
        var attributes = ParseArrayArgument(arguments[usesScopedOps ? 2 : 1]);
        var element = WxmlNode.CreateElement(tag);
        var baseOffset = 0;

        for (var index = 0; index + 1 < attributes.Count; index += 2)
        {
            var attributeName = attributes[index] as string
                ?? throw new FormatException("Compiled attribute arrays must alternate between names and offsets.");

            var offset = Convert.ToInt32(attributes[index + 1], System.Globalization.CultureInfo.InvariantCulture);
            if (baseOffset + offset < 0)
            {
                element.Attributes[attributeName] = null;
                continue;
            }

            element.Attributes[attributeName] = context.ResolveAttributeExpression(attributeName, context.CurrentZGroup, baseOffset + offset);
            if (baseOffset == 0)
            {
                baseOffset = offset;
            }
        }

        return element;
    }

    private static List<RenderStatement> ParseStatements(string code)
    {
        var statements = new List<RenderStatement>();
        var index = 0;

        while (true)
        {
            index = JavaScriptParsing.SkipTrivia(code, index);
            if (index >= code.Length)
            {
                break;
            }

            if (code.AsSpan(index).StartsWith("if(".AsSpan()))
            {
                var ifStatement = ParseIfStatement(code, ref index);
                statements.Add(ifStatement);
                continue;
            }

            if (code.AsSpan(index).StartsWith("var ".AsSpan()))
            {
                statements.Add(ParseVariableStatement(code, ref index));
                continue;
            }

            if (code.AsSpan(index).StartsWith("return ".AsSpan()))
            {
                statements.Add(ParseReturnStatement(code, ref index));
                continue;
            }

            statements.Add(ParseExpressionStatement(code, ref index));
        }

        return statements;
    }

    private static IfStatementNode ParseIfStatement(string code, ref int index)
    {
        index += 2;
        index = JavaScriptParsing.SkipTrivia(code, index);

        var conditionStart = index;
        var conditionEnd = JavaScriptParsing.FindMatching(code, conditionStart, '(', ')');
        var condition = code[(conditionStart + 1)..conditionEnd];
        index = JavaScriptParsing.SkipTrivia(code, conditionEnd + 1);

        var consequent = ParseBlock(code, ref index);
        index = JavaScriptParsing.SkipTrivia(code, index);

        var node = new IfStatementNode(condition, consequent);

        if (code.AsSpan(index).StartsWith("else".AsSpan()))
        {
            index = JavaScriptParsing.SkipTrivia(code, index + 4);
            if (code.AsSpan(index).StartsWith("if".AsSpan()))
            {
                node.ElseIf = ParseIfStatement(code, ref index);
            }
            else
            {
                node.Alternate = ParseBlock(code, ref index);
            }
        }

        return node;
    }

    private static List<RenderStatement> ParseBlock(string code, ref int index)
    {
        index = JavaScriptParsing.SkipTrivia(code, index);
        if (index >= code.Length || code[index] != '{')
        {
            throw new FormatException("Expected '{' while parsing a render-function block.");
        }

        var end = JavaScriptParsing.FindMatching(code, index, '{', '}');
        var body = code[(index + 1)..end];
        index = end + 1;

        return ParseStatements(body);
    }

    private static RenderStatement ParseVariableStatement(string code, ref int index)
    {
        index += 4;
        index = JavaScriptParsing.SkipTrivia(code, index);

        var nameStart = index;
        while (index < code.Length && (char.IsLetterOrDigit(code[index]) || code[index] is '_' or '$'))
        {
            index++;
        }

        var variableName = code[nameStart..index];
        index = JavaScriptParsing.SkipTrivia(code, index);

        if (index >= code.Length || code[index] != '=')
        {
            throw new FormatException($"Expected '=' after variable '{variableName}'.");
        }

        index = JavaScriptParsing.SkipTrivia(code, index + 1);
        var expressionStart = index;

        if (code.AsSpan(index).StartsWith("function".AsSpan()))
        {
            var bodyStart = code.IndexOf('{', index);
            var bodyEnd = JavaScriptParsing.FindMatching(code, bodyStart, '{', '}');
            index = JavaScriptParsing.SkipTrivia(code, bodyEnd + 1);

            if (index < code.Length && code[index] == ';')
            {
                index++;
            }

            return new FunctionStatement(variableName, code[expressionStart..(bodyEnd + 1)]);
        }

        var expressionEnd = FindStatementEnd(code, index);
        var expression = code[expressionStart..expressionEnd].Trim();
        index = Math.Min(expressionEnd + 1, code.Length);

        return new VariableStatement(variableName, expression);
    }

    private static RenderStatement ParseReturnStatement(string code, ref int index)
    {
        index += "return ".Length;
        var end = FindStatementEnd(code, index);
        var variableName = code[index..end].Trim();
        index = Math.Min(end + 1, code.Length);
        return new ReturnStatement(variableName);
    }

    private static RenderStatement ParseExpressionStatement(string code, ref int index)
    {
        var end = FindStatementEnd(code, index);
        var expression = code[index..end].Trim();
        index = Math.Min(end + 1, code.Length);
        return new RawExpressionStatement(expression);
    }

    private static int FindStatementEnd(string code, int startIndex)
    {
        var parenDepth = 0;
        var braceDepth = 0;
        var bracketDepth = 0;
        var inString = false;
        char quote = '\0';

        for (var index = startIndex; index < code.Length; index++)
        {
            var current = code[index];

            if (inString)
            {
                if (current == '\\')
                {
                    index++;
                    continue;
                }

                if (current == quote)
                {
                    inString = false;
                }

                continue;
            }

            if (current is '\'' or '"')
            {
                inString = true;
                quote = current;
                continue;
            }

            switch (current)
            {
                case '(':
                    parenDepth++;
                    break;
                case ')':
                    parenDepth--;
                    break;
                case '{':
                    braceDepth++;
                    break;
                case '}':
                    if (braceDepth == 0 && parenDepth == 0 && bracketDepth == 0)
                    {
                        return index;
                    }

                    braceDepth--;
                    break;
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    bracketDepth--;
                    break;
                case '\r':
                case '\n' when parenDepth == 0 && braceDepth == 0 && bracketDepth == 0:
                    return index;
                case ';' when parenDepth == 0 && braceDepth == 0 && bracketDepth == 0:
                    return index;
            }
        }

        return code.Length;
    }

    private static bool TryMatchCall(string expression, string callee, out List<string> arguments)
    {
        arguments = new List<string>();
        var trimmed = expression.Trim();
        var openParen = trimmed.IndexOf('(');
        if (openParen < 0)
        {
            return false;
        }

        if (!string.Equals(trimmed[..openParen].Trim(), callee, StringComparison.Ordinal))
        {
            return false;
        }

        var closeParen = JavaScriptParsing.FindMatching(trimmed, openParen, '(', ')');
        if (closeParen != trimmed.Length - 1)
        {
            return false;
        }

        arguments = SplitArguments(trimmed[(openParen + 1)..closeParen]);
        return true;
    }

    private static List<string> SplitArguments(string arguments)
    {
        var result = new List<string>();
        var start = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inString = false;
        char quote = '\0';

        for (var index = 0; index < arguments.Length; index++)
        {
            var current = arguments[index];

            if (inString)
            {
                if (current == '\\')
                {
                    index++;
                    continue;
                }

                if (current == quote)
                {
                    inString = false;
                }

                continue;
            }

            if (current is '\'' or '"')
            {
                inString = true;
                quote = current;
                continue;
            }

            switch (current)
            {
                case '(':
                    parenDepth++;
                    break;
                case ')':
                    parenDepth--;
                    break;
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    bracketDepth--;
                    break;
                case '{':
                    braceDepth++;
                    break;
                case '}':
                    braceDepth--;
                    break;
                case ',' when parenDepth == 0 && bracketDepth == 0 && braceDepth == 0:
                    result.Add(arguments[start..index].Trim());
                    start = index + 1;
                    break;
            }
        }

        var tail = arguments[start..].Trim();
        if (tail.Length > 0)
        {
            result.Add(tail);
        }

        return result;
    }

    private static string ParseStringArgument(string value)
    {
        return LooseJavaScriptValueParser.ParseValue(value) as string
            ?? throw new FormatException($"Expected string literal but found '{value}'.");
    }

    private static int ParseIntegerArgument(string value)
    {
        var resolved = LooseJavaScriptValueParser.ParseValue(value);
        return Convert.ToInt32(resolved, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static List<object?> ParseArrayArgument(string value)
    {
        return LooseJavaScriptValueParser.ParseValue(value) as List<object?>
            ?? throw new FormatException("Expected array literal.");
    }

    private static string ResolvePathArgument(string value, IReadOnlyList<string> xValues)
    {
        var trimmed = value.Trim();
        var match = Regex.Match(trimmed, @"x\[(\d+)\]");
        if (match.Success)
        {
            var index = int.Parse(match.Groups[1].Value);
            if (index >= 0 && index < xValues.Count)
            {
                return xValues[index];
            }
        }

        return ParseStringArgument(trimmed);
    }

    private static string ExtractGroupId(string expression)
    {
        var match = Regex.Match(expression, @"gz\$gwx_(.+?)\(");
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static string ReadQuotedString(string text, ref int index)
    {
        var start = index;
        var quote = text[index++];

        while (index < text.Length)
        {
            if (text[index] == '\\')
            {
                index += 2;
                continue;
            }

            if (text[index] == quote)
            {
                index++;
                return LooseJavaScriptValueParser.ParseValue(text[start..index]) as string
                    ?? throw new FormatException("Expected a quoted string.");
            }

            index++;
        }

        throw new FormatException("Unterminated quoted string.");
    }

    private static string RestoreExpression(object? ops, bool withScope)
    {
        if (ops is null)
        {
            return string.Empty;
        }

        if (ops is not List<object?> list || list.Count == 0)
        {
            return withScope ? ToWxExpression(ops) : ToWxText(ops);
        }

        if (list[0] is long longCode)
        {
            return RestorePrimitiveExpression(list, (int)longCode, withScope);
        }

        if (list[0] is double doubleCode)
        {
            return RestorePrimitiveExpression(list, (int)doubleCode, withScope);
        }

        if (list[0] is not List<object?> opcode || opcode.Count == 0)
        {
            return withScope ? ToWxExpression(list) : ToWxText(list);
        }

        return opcode[0] switch
        {
            long value => RestoreVirtualExpression((int)value, list, withScope),
            double value => RestoreVirtualExpression((int)value, list, withScope),
            _ => ScopeExpression($"__unknown:{SerializeValue(list)}", withScope)
        };
    }

    private static string RestorePrimitiveExpression(List<object?> ops, int code, bool withScope)
    {
        return code switch
        {
            1 => ScopeExpression(ToWxExpression(ops[1]), withScope),
            3 => withScope ? ToWxExpression(ops[1]) : ops[1]?.ToString() ?? string.Empty,
            11 => string.Concat(ops.Skip(1).Select(value => RestoreExpression(value, withScope))),
            _ => ScopeExpression($"__unknown:{SerializeValue(ops)}", withScope)
        };
    }

    private static string RestoreVirtualExpression(int opCode, List<object?> ops, bool withScope)
    {
        return opCode switch
        {
            2 => RestoreBinaryExpression(ops, withScope),
            4 => RestoreExpression(ops[1], true),
            5 => RestoreArrayMerge(ops, withScope),
            6 => RestorePropertyAccess(ops, withScope),
            7 => CreateVariableMarker(ops[1]),
            8 => ScopeExpression("{" + $"{ops[1]}:{RestoreExpression(ops[2], true)}" + "}", withScope),
            9 => ScopeExpression("{" + $"{TrimObject(ops[1])},{TrimObject(ops[2])}" + "}", withScope),
            10 => "..." + RestoreExpression(ops[1], true),
            12 => RestoreExpression(ops[1], true) + "(" + TrimArray(RestoreExpression(ops[2], true)) + ")",
            _ => ScopeExpression($"__unknown:{SerializeValue(ops)}", withScope)
        };
    }

    private static string RestoreBinaryExpression(List<object?> ops, bool withScope)
    {
        if (ops[0] is not List<object?> opcode || opcode.Count < 2)
        {
            return ScopeExpression($"__unknown:{SerializeValue(ops)}", withScope);
        }

        var operatorText = opcode[1]?.ToString() ?? string.Empty;
        return operatorText switch
        {
            "?:" => ScopeExpression(
                $"{RestoreExpression(ops[1], true)}?{RestoreExpression(ops[2], true)}:{RestoreExpression(ops[3], true)}",
                withScope),
            "!" or "~" => ScopeExpression($"{operatorText}{RestoreExpression(ops[1], true)}", withScope),
            "-" when ops.Count == 2 => ScopeExpression($"-{RestoreExpression(ops[1], true)}", withScope),
            _ when ops.Count > 2 => ScopeExpression(
                $"{WrapBinaryOperand(RestoreExpression(ops[1], true), operatorText)}" +
                $"{operatorText}" +
                $"{WrapBinaryOperand(RestoreExpression(ops[2], true), operatorText)}",
                withScope),
            _ => ScopeExpression($"__unknown:{SerializeValue(ops)}", withScope)
        };
    }

    private static string RestoreArrayMerge(List<object?> ops, bool withScope)
    {
        if (ops.Count == 1)
        {
            return ScopeExpression("[]", withScope);
        }

        if (ops.Count == 2)
        {
            return ScopeExpression("[" + RestoreExpression(ops[1], true) + "]", withScope);
        }

        var left = RestoreExpression(ops[1], true);
        var right = RestoreExpression(ops[2], true);
        return ScopeExpression("[" + TrimArray(left) + "," + right + "]", withScope);
    }

    private static string RestorePropertyAccess(List<object?> ops, bool withScope)
    {
        var target = RestoreExpression(ops[1], true);
        var member = RestoreExpression(ops[2], true);

        if (JavaScriptParsing.LooksLikeIdentifier(member))
        {
            return ScopeExpression($"{target}.{member}", withScope);
        }

        return ScopeExpression($"{target}[{member}]", withScope);
    }

    private static string CreateVariableMarker(object? expression)
    {
        if (expression is List<object?> nested &&
            nested.Count >= 2 &&
            nested[0] is long primitive && primitive == 3)
        {
            return nested[1]?.ToString() ?? string.Empty;
        }

        if (expression is List<object?> nestedDouble &&
            nestedDouble.Count >= 2 &&
            nestedDouble[0] is double primitiveDouble && Math.Abs(primitiveDouble - 3) < double.Epsilon)
        {
            return nestedDouble[1]?.ToString() ?? string.Empty;
        }

        return $"__unknown:{SerializeValue(expression)}";
    }

    private static string ToWxExpression(object? value)
    {
        return value switch
        {
            null => "null",
            string text => QuoteString(text),
            bool boolean => boolean ? "true" : "false",
            IList<object?> list => "[" + string.Join(",", list.Select(ToWxExpression)) + "]",
            IDictionary<string, object?> dict => "{" + string.Join(",", dict.Select(pair => $"{pair.Key}:{ToWxExpression(pair.Value)}")) + "}",
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static string ToWxText(object? value)
    {
        return value switch
        {
            string text => text,
            _ => "{{" + ToWxExpression(value) + "}}"
        };
    }

    private static string QuoteString(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        builder.Append('\'');

        foreach (char ch in value)
        {
            builder.Append(ch switch
            {
                '\\' => "\\\\",
                '\'' => "\\'",
                '"' => "\\\"",
                '\r' => "\\r",
                '\n' => "\\n",
                '\t' => "\\t",
                '\b' => "\\b",
                '\f' => "\\f",
                '\u2028' => "\\u2028",
                '\u2029' => "\\u2029",
                _ when char.IsControl(ch) => $"\\u{(int)ch:X4}",
                _ => ch.ToString()
            });
        }

        builder.Append('\'');
        return builder.ToString();
    }

    private static string WrapBinaryOperand(string expression, string parentOperator)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return expression;
        }

        if (parentOperator != "?:" && ContainsTopLevelConditional(expression))
        {
            return Parenthesize(expression);
        }

        return expression;
    }

    private static string Parenthesize(string expression)
    {
        string trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return expression;
        }

        if (trimmed[0] == '(' &&
            JavaScriptParsing.FindMatching(trimmed, 0, '(', ')') == trimmed.Length - 1)
        {
            return trimmed;
        }

        return "(" + trimmed + ")";
    }

    private static bool ContainsTopLevelConditional(string expression)
    {
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inTemplate = false;
        var previous = '\0';

        for (var index = 0; index < expression.Length; index++)
        {
            char current = expression[index];

            if (inSingleQuote || inDoubleQuote || inTemplate)
            {
                if (current == '\\')
                {
                    index++;
                    if (index < expression.Length)
                    {
                        previous = expression[index];
                    }

                    continue;
                }

                if ((inSingleQuote && current == '\'') ||
                    (inDoubleQuote && current == '"') ||
                    (inTemplate && current == '`'))
                {
                    inSingleQuote = false;
                    inDoubleQuote = false;
                    inTemplate = false;
                }

                previous = current;
                continue;
            }

            if (current == '\'' && previous != '\\')
            {
                inSingleQuote = true;
                previous = current;
                continue;
            }

            if (current == '"' && previous != '\\')
            {
                inDoubleQuote = true;
                previous = current;
                continue;
            }

            if (current == '`' && previous != '\\')
            {
                inTemplate = true;
                previous = current;
                continue;
            }

            switch (current)
            {
                case '(':
                    parenDepth++;
                    break;
                case ')':
                    parenDepth--;
                    break;
                case '[':
                    bracketDepth++;
                    break;
                case ']':
                    bracketDepth--;
                    break;
                case '{':
                    braceDepth++;
                    break;
                case '}':
                    braceDepth--;
                    break;
                case '?' when parenDepth == 0 && bracketDepth == 0 && braceDepth == 0:
                    return true;
            }

            previous = current;
        }

        return false;
    }

    private static string ScopeExpression(string value, bool withScope)
    {
        if (withScope)
        {
            return value;
        }

        if (value.StartsWith("{", StringComparison.Ordinal) && value.EndsWith("}", StringComparison.Ordinal))
        {
            return value;
        }

        return "{{" + value + "}}";
    }

    private static string WrapBindingExpression(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.StartsWith("{{", StringComparison.Ordinal) &&
            trimmed.EndsWith("}}", StringComparison.Ordinal))
        {
            return trimmed;
        }

        if (trimmed.StartsWith("{", StringComparison.Ordinal) &&
            trimmed.EndsWith("}", StringComparison.Ordinal))
        {
            // Avoid emitting "{{{...}}}", which WXML parses poorly for object literals.
            return "{{ " + trimmed + " }}";
        }

        return "{{" + trimmed + "}}";
    }

    private static bool ShouldPreserveRawAttribute(string attributeName)
    {
        return attributeName.StartsWith("bind", StringComparison.Ordinal) ||
               attributeName.StartsWith("catch", StringComparison.Ordinal) ||
               attributeName.StartsWith("capture-bind", StringComparison.Ordinal) ||
               attributeName.StartsWith("capture-catch", StringComparison.Ordinal) ||
               attributeName.StartsWith("mut-bind", StringComparison.Ordinal) ||
               string.Equals(attributeName, "slot", StringComparison.Ordinal);
    }

    private static bool TryGetStaticStringLiteral(object? expression, out string value)
    {
        value = string.Empty;

        if (expression is not List<object?> list || list.Count < 2)
        {
            return false;
        }

        if (list[0] is long longCode)
        {
            return TryReadStaticStringLiteral(list, (int)longCode, out value);
        }

        if (list[0] is double doubleCode)
        {
            return TryReadStaticStringLiteral(list, (int)doubleCode, out value);
        }

        return false;
    }

    private static bool TryReadStaticStringLiteral(List<object?> list, int code, out string value)
    {
        value = string.Empty;

        if (code is not 1 and not 3)
        {
            return false;
        }

        if (list[1] is not string text)
        {
            return false;
        }

        value = text;
        return true;
    }

    private static bool LooksLikeJavaScriptExpressionLiteral(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if ((trimmed[0] == '[' && trimmed[^1] == ']') ||
            (trimmed[0] == '{' && trimmed[^1] == '}'))
        {
            return true;
        }

        if (SimpleMemberExpressionRegex.IsMatch(trimmed))
        {
            return true;
        }

        return trimmed.Contains("?", StringComparison.Ordinal) ||
               trimmed.Contains("+", StringComparison.Ordinal) ||
               trimmed.Contains("&&", StringComparison.Ordinal) ||
               trimmed.Contains("||", StringComparison.Ordinal) ||
               trimmed.Contains("(", StringComparison.Ordinal) ||
               trimmed.Contains(")", StringComparison.Ordinal) ||
               trimmed.Contains("[", StringComparison.Ordinal) ||
               trimmed.Contains("]", StringComparison.Ordinal);
    }

    private static string TrimArray(string value)
    {
        return value.StartsWith("[", StringComparison.Ordinal) && value.EndsWith("]", StringComparison.Ordinal)
            ? value[1..^1].Trim()
            : value;
    }

    private static string TrimObject(object? value)
    {
        var expression = RestoreExpression(value, true);
        return expression.StartsWith("{", StringComparison.Ordinal) && expression.EndsWith("}", StringComparison.Ordinal)
            ? expression[1..^1].Trim()
            : expression;
    }

    private static string SerializeValue(object? value)
    {
        return value switch
        {
            null => "null",
            string text => QuoteString(text),
            IList<object?> list => "[" + string.Join(",", list.Select(SerializeValue)) + "]",
            IDictionary<string, object?> dict => "{" + string.Join(",", dict.Select(pair => $"{pair.Key}:{SerializeValue(pair.Value)}")) + "}",
            IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static string RenderNode(WxmlNode node, int depth)
    {
        if (node.IsTextNode)
        {
            return new string(' ', depth * 4) + node.TextContent + Environment.NewLine;
        }

        if (node.Tag == "block" && node.Attributes.Count == 0)
        {
            return string.Concat(node.Children.Select(child => RenderNode(child, depth)));
        }

        var indent = new string(' ', depth * 4);
        var attributes = string.Concat(node.Attributes.Select(attribute =>
            attribute.Value is null ? $" {attribute.Key}" : $" {attribute.Key}=\"{EscapeAttributeValue(attribute.Value)}\""));

        if (node.Children.Count == 0)
        {
            return $"{indent}<{node.Tag}{attributes}></{node.Tag}>{Environment.NewLine}";
        }

        var builder = new StringBuilder();
        builder.Append($"{indent}<{node.Tag}{attributes}>{Environment.NewLine}");
        foreach (var child in node.Children)
        {
            builder.Append(RenderNode(child, depth + 1));
        }

        builder.Append($"{indent}</{node.Tag}>{Environment.NewLine}");
        return builder.ToString();
    }

    private static string EscapeAttributeValue(string value)
    {
        return value.Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private sealed class AnalysisContext
    {
        public AnalysisContext(
            string sourcePath,
            IReadOnlyList<string> paths,
            IReadOnlyDictionary<string, List<object?>> zGroups,
            ReconstructionStageResult result)
        {
            SourcePath = sourcePath;
            Paths = paths;
            ZGroups = zGroups;
            Result = result;
        }

        public string SourcePath { get; }

        public string CurrentZGroup { get; set; } = string.Empty;

        public Dictionary<string, WxmlNode> NamedNodes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, RenderFunction> GeneratorFunctions { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Paths { get; }

        public IReadOnlyDictionary<string, List<object?>> ZGroups { get; }

        public ReconstructionStageResult Result { get; }

        public WxmlNode? ResolveNode(string variableName, IDictionary<string, WxmlNode> shadowBindings)
        {
            if (shadowBindings.TryGetValue(variableName, out var shadow))
            {
                return shadow;
            }

            return NamedNodes.TryGetValue(variableName, out var named) ? named : null;
        }

        public string ResolveTextExpression(string groupId, int index)
        {
            if (!TryGetExpression(groupId, index, out object? expression))
            {
                return "{{__missing_op__}}";
            }

            return RestoreExpression(expression, false);
        }

        public string ResolveBindingExpression(string groupId, int index)
        {
            if (!TryGetExpression(groupId, index, out object? expression))
            {
                return "{{__missing_op__}}";
            }

            return WrapBindingExpression(RestoreExpression(expression, true));
        }

        public string ResolveAttributeExpression(string attributeName, string groupId, int index)
        {
            if (!TryGetExpression(groupId, index, out object? expression))
            {
                return "{{__missing_op__}}";
            }

            if (ShouldPreserveRawAttribute(attributeName))
            {
                return RestoreExpression(expression, false);
            }

            if (TryGetStaticStringLiteral(expression, out string literal) &&
                !LooksLikeJavaScriptExpressionLiteral(literal))
            {
                return literal;
            }

            if (TryGetStaticStringLiteral(expression, out literal))
            {
                return WrapBindingExpression(literal);
            }

            return WrapBindingExpression(RestoreExpression(expression, true));
        }

        private bool TryGetExpression(string groupId, int index, out object? expression)
        {
            expression = null;

            if (!ZGroups.TryGetValue(groupId, out var expressions))
            {
                Result.MarkIncomplete($"Missing gz$gwx group '{groupId}' while reconstructing '{SourcePath}'.");
                return false;
            }

            if (index < 0 || index >= expressions.Count)
            {
                Result.MarkIncomplete($"Missing op index {index} in gz$gwx_{groupId} for '{SourcePath}'.");
                return false;
            }

            expression = expressions[index];
            return true;
        }
    }

    private sealed class WxmlNode
    {
        private WxmlNode(string tag, bool isTextNode, string textContent)
        {
            Tag = tag;
            IsTextNode = isTextNode;
            TextContent = textContent;
        }

        public string Tag { get; }

        public bool IsTextNode { get; }

        public string TextContent { get; }

        public Dictionary<string, string?> Attributes { get; } = new(StringComparer.Ordinal);

        public List<WxmlNode> Children { get; } = new();

        public static WxmlNode CreateElement(string tag) => new(tag, false, string.Empty);

        public static WxmlNode CreateBlock() => new("block", false, string.Empty);

        public static WxmlNode CreateText(string content) => new("__text__", true, content);
    }

    private abstract record RenderStatement;

    private sealed record VariableStatement(string VariableName, string ExpressionText) : RenderStatement;

    private sealed record FunctionStatement(string Name, string FunctionText) : RenderStatement;

    private sealed record RawExpressionStatement(string ExpressionText) : RenderStatement;

    private sealed record ReturnStatement(string VariableName) : RenderStatement;

    private sealed record class IfStatementNode : RenderStatement
    {
        public IfStatementNode(string conditionText, List<RenderStatement> consequent)
        {
            ConditionText = conditionText;
            Consequent = consequent;
        }

        public string ConditionText { get; }

        public List<RenderStatement> Consequent { get; }

        public IfStatementNode? ElseIf { get; set; }

        public List<RenderStatement>? Alternate { get; set; }
    }

    private sealed record RenderFunction(string Name, string[] Parameters, string Body)
    {
        public RenderFunction(string name, string functionText)
            : this(name, Array.Empty<string>(), functionText)
        {
        }
    }
}
