using Nornia.Desktop.Code;
using Nornia.Desktop;

namespace Nornia.Tests;

public sealed class CodeSymbolModelTests
{
    private static CodeFileType CSharp() => new("csharp", "C#", "C#", Codicons.File, CodeOutlineKind.CSharp);
    private static CodeFileType Xml() => new("xml", "XML", "XML", Codicons.File, CodeOutlineKind.Xml);
    private static CodeFileType Json() => new("json", "JSON", string.Empty, Codicons.File, CodeOutlineKind.Json);

    [Fact]
    public void CSharp_UsesVisibleSymbolAncestorsAndSeparateBraceFoldRange()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            namespace Demo
            {
                class Calculator
                {
                    void Add()
                    {
                    }
                }
            }
            """, CSharp().OutlineKind);

        var type = Assert.Single(document.All, node => node.ShowInOutline && node.Kind == "type");
        var method = Assert.Single(document.All, node => node.ShowInOutline && node.Name == "Add");
        Assert.Equal("Calculator", type.Name);
        Assert.Equal(3, type.Range.StartLine);
        Assert.Equal(4, type.FoldingRange.StartLine);
        Assert.Equal(method, document.FindDeepestContaining(6));
        Assert.Equal(["Demo", "Calculator", "Add"], document.GetAncestors(method).Select(node => node.Name).ToArray());
        Assert.Contains(type.VisibleChildren, node => ReferenceEquals(node, method));
    }

    [Fact]
    public void Xml_UsesTheActualClosingTagAndPreservesItForFolding()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            <Project>
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <UseWPF>true</UseWPF>
              </PropertyGroup>
            </Project>
            """, Xml().OutlineKind);

        var group = Assert.Single(document.All, node => node.Name == "PropertyGroup");
        Assert.Equal(2, group.Range.StartLine);
        Assert.Equal(5, group.Range.EndLine);
        Assert.Contains(document.ToFoldSections(), section =>
            section.StartLine == 2 && section.EndLine == 5 && section.PreserveEndLine);
        Assert.Equal("UseWPF", document.FindDeepestContaining(4, 20)?.Name);
    }

    [Fact]
    public void Json_BuildsNestedPropertyRangesAndKeepsCompletedNodesAfterMalformedTail()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            {
              "outer": {
                "inner": 1
              }
            }
            """, Json().OutlineKind);

        var inner = Assert.Single(document.All, node => node.ShowInOutline && node.Name == "inner");
        Assert.Equal(["outer", "inner"], document.GetAncestors(inner).Select(node => node.Name).ToArray());
        Assert.Equal(inner, document.FindDeepestContaining(3, 5));

        var partial = CodeSymbolAnalyzer.Instance.Analyze("<Project>\n  <Name>ok</Name>\n  <Broken>", Xml().OutlineKind);
        Assert.Contains(partial.All, node => node.Name == "Name");
    }

    [Fact]
    public void Json_ChineseKeysUseCharacterColumnsForSelectionAndCaretLookup()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            {
              "名称": "示例", "岗位号": 42
            }
            """, Json().OutlineKind);

        var name = Assert.Single(document.All, node => node.Name == "名称");
        var job = Assert.Single(document.All, node => node.Name == "岗位号");

        // Columns count UTF-16 characters, not UTF-8 bytes: 名称 starts after two spaces and
        // the opening quote, 岗位号 after the first pair, comma and space.
        Assert.Equal((2, 4, 6), (name.SelectionRange.StartLine, name.SelectionRange.StartColumn, name.SelectionRange.EndColumn));
        Assert.Equal((2, 16, 19), (job.SelectionRange.StartLine, job.SelectionRange.StartColumn, job.SelectionRange.EndColumn));
        Assert.Same(name, document.FindDeepestContaining(2, 5));
        Assert.Same(job, document.FindDeepestContaining(2, 17));
    }

    [Fact]
    public void Xml_SelectionRangeCoversTheElementNameOnly()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            <root>
              <child attr="1">
                <leaf/>
              </child>
            </root>
            """, Xml().OutlineKind);

        var root = Assert.Single(document.All, node => node.Name == "root");
        var child = Assert.Single(document.All, node => node.Name == "child");
        var leaf = Assert.Single(document.All, node => node.Name == "leaf");

        Assert.Equal((1, 2, 6), (root.SelectionRange.StartLine, root.SelectionRange.StartColumn, root.SelectionRange.EndColumn));
        Assert.Equal((2, 4, 9), (child.SelectionRange.StartLine, child.SelectionRange.StartColumn, child.SelectionRange.EndColumn));
        Assert.Equal((3, 6, 10), (leaf.SelectionRange.StartLine, leaf.SelectionRange.StartColumn, leaf.SelectionRange.EndColumn));
        Assert.Equal((3, 5, 3, 12), (leaf.Range.StartLine, leaf.Range.StartColumn, leaf.Range.EndLine, leaf.Range.EndColumn));
    }

    [Fact]
    public void Python_OutlineContainsDefinitionsOnly_WithIndentationHierarchy()
    {
        Assert.Equal(CodeOutlineKind.Python, CodeFileTypeRegistry.Instance.FromExtension(".py").OutlineKind);
        Assert.Equal(CodeOutlineKind.Python, CodeFileTypeRegistry.Instance.FromExtension(".pyw").OutlineKind);
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            import os

            class A:
                def method(self, x):
                    y = x + 1
                    return y

            def top():
                pass
            """, CodeOutlineKind.Python);

        Assert.Equal(["A", "method", "top"], document.All.Where(node => node.ShowInOutline).Select(node => node.Name).ToArray());
        var type = Assert.Single(document.All, node => node.Name == "A");
        var method = Assert.Single(document.All, node => node.Name == "method");
        var top = Assert.Single(document.All, node => node.Name == "top");

        Assert.Equal("type", type.Kind);
        Assert.Equal(["A", "method"], document.GetAncestors(method).Select(node => node.Name).ToArray());
        // The block ends on its last statement, not on the blank line before the next definition.
        Assert.Equal((3, 1, 6, 17), (type.Range.StartLine, type.Range.StartColumn, type.Range.EndLine, type.Range.EndColumn));
        Assert.Equal((4, 9, 4, 15), (method.SelectionRange.StartLine, method.SelectionRange.StartColumn,
            method.SelectionRange.StartLine, method.SelectionRange.EndColumn));
        Assert.Equal((8, 5, 8, 8), (top.SelectionRange.StartLine, top.SelectionRange.StartColumn,
            top.SelectionRange.StartLine, top.SelectionRange.EndColumn));
    }

    [Fact]
    public void Yaml_OutlineContainsMappingKeysOnly_AndListItemsSelectTheKey()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            name: demo
            list:
              - a: 1
                b: 2
            script: |
              echo hi
            other: 3
            """, CodeOutlineKind.Indentation);

        Assert.Equal(["name", "list", "a", "b", "script", "other"],
            document.All.Where(node => node.ShowInOutline).Select(node => node.Name).ToArray());
        var item = Assert.Single(document.All, node => node.Name == "a");
        Assert.Equal(5, item.SelectionRange.StartColumn);
        var script = Assert.Single(document.All, node => node.Name == "script");
        Assert.Same(script, document.FindDeepestContaining(6, 3));
    }

    [Fact]
    public void CSharp_SelectsDeclarationIdentifiersAndIncludesFieldsEventsAndEnumMembers()
    {
        var document = CodeSymbolAnalyzer.Instance.Analyze("""
            using System;

            [Serializable]
            public class C
            {
                public const int X = 1;
                public int Field;
                public event Action? Changed;
                public enum E { A, B }
                public void M() { }
                public static C operator +(C a, C b) => a;
            }
            """, CSharp().OutlineKind);

        foreach (var name in new[] { "C", "X", "Field", "Changed", "E", "A", "B", "M", "+" })
        {
            Assert.Contains(document.All, node => node.ShowInOutline && node.Name == name);
        }

        // The attribute belongs to the type range (folding starts there), while navigation
        // selects the identifier on the declaration line.
        var type = Assert.Single(document.All, node => node.ShowInOutline && node.Kind == "type" && node.Name == "C");
        Assert.Equal(3, type.Range.StartLine);
        Assert.Equal((4, 14, 4, 15), (type.SelectionRange.StartLine, type.SelectionRange.StartColumn,
            type.SelectionRange.StartLine, type.SelectionRange.EndColumn));

        // Same-line siblings resolve by column, not by the first symbol on the line.
        Assert.Equal("A", document.FindDeepestContaining(9, 21)?.Name);
        Assert.Equal("B", document.FindDeepestContaining(9, 24)?.Name);
        Assert.Equal("E", document.FindDeepestContaining(9, 17)?.Name);
    }
}
