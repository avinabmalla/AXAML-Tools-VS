using System.Linq;
using Avalonia.Ide.CompletionEngine.Navigation;
using Xunit;

namespace CompletionEngineTests
{
    public class BindingPathTests
    {
        private const string Header =
            "<Window xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:vm=\"using:App.ViewModels\" x:DataType=\"vm:Main\">";

        private sealed class FakeTypes : IXamlTypeSource
        {
            public string ResolveType(string xmlns, string localName) => "Avalonia.Controls." + localName;

            public string FindEventOwner(string typeName, string eventName, bool attached) => eventName == "Click" ? typeName : null;
        }

        private static string[] Checkable(string body, bool compiled = true) =>
            XamlBindingPaths.FindCheckable(XamlDocument.Parse(Header + body + "</Window>"), compiled, typeSource: new FakeTypes())
                .Select(p => p.RootTypeName + ":" + string.Join(".", p.Segments.Select(s => s.Name + s.Suffix)))
                .ToArray();

        [Theory]
        [InlineData("<A T=\"{Binding Name}\"/>", "App.ViewModels.Main:Name")]
        [InlineData("<A T=\"{Binding !Items[0].Name, Mode=OneWay}\"/>", "App.ViewModels.Main:Items[0].Name")]
        [InlineData("<A T=\"{Binding Path=Task^.Name}\"/>", "App.ViewModels.Main:Task^.Name")]
        [InlineData("<A T=\"{Binding Name, DataType=vm:Other}\"/>", "App.ViewModels.Other:Name")]
        [InlineData("<A T=\"{Binding $parent[Button].Tag}\"/>", "Avalonia.Controls.Button:Tag")]
        [InlineData("<Slider x:Name=\"S\"/><A T=\"{Binding #S.Value}\"/>", "Avalonia.Controls.Slider:Value")]
        [InlineData("<A DataContext=\"{Binding Child}\"/>", "App.ViewModels.Main:Child")]
        [InlineData("<DataTemplate DataType=\"vm:Item\"><A T=\"{Binding Name}\"/></DataTemplate>", "App.ViewModels.Item:Name")]
        public void Finds_Paths_And_Their_Start_Type(string body, string expected) =>
            Assert.Equal(new[] { expected }, Checkable(body));

        [Theory]
        [InlineData("<ListBox.ItemTemplate><DataTemplate><A T=\"{Binding Name}\"/></DataTemplate></ListBox.ItemTemplate>")]
        [InlineData("<Panel DataContext=\"{x:Null}\"><A T=\"{Binding Name}\"/></Panel>")]
        [InlineData("<Panel><Panel.DataContext><vm:Other/></Panel.DataContext><A T=\"{Binding Name}\"/></Panel>")]
        [InlineData("<A x:DataType=\"vm:Other\" DataContext=\"{Binding Child}\"/>")]
        [InlineData("<A T=\"{Binding Name, ElementName=Foo}\"/>")]
        [InlineData("<A T=\"{Binding Name, Source={StaticResource Foo}}\"/>")]
        [InlineData("<A T=\"{Binding ((vm:Other)Child).Name}\"/>")]
        [InlineData("<A T=\"{Binding $parent[1].Name}\"/>")]
        [InlineData("<A T=\"{Binding}\"/>")]
        [InlineData("<A T=\"{ReflectionBinding Name}\"/>")]
        [InlineData("<A x:CompileBindings=\"False\" T=\"{Binding Name}\"/>")]
        [InlineData("<DataGridTextColumn Binding=\"{Binding Name}\"/>")]
        public void Skips_Paths_Whose_Type_Is_Uncertain(string body) => Assert.Empty(Checkable(body));

        [Fact]
        public void Follows_The_Compiled_Bindings_Default()
        {
            Assert.Empty(Checkable("<A T=\"{Binding Name}\"/>", compiled: false));
            Assert.Single(Checkable("<A T=\"{CompiledBinding Name}\"/>", compiled: false));
            Assert.Single(Checkable("<A x:CompileBindings=\"True\" T=\"{Binding Name}\"/>", compiled: false));
        }

        [Theory]
        [InlineData("{Binding |}", "", "")]
        [InlineData("{Binding Na|}", "", "Na")]
        [InlineData("{Binding Path=Na|, Mode=OneWay}", "", "Na")]
        [InlineData("{Binding Child.Na|", "Child", "Na")]
        [InlineData("{Binding !Items[0].|}", "Items[0]", "")]
        [InlineData("{Binding A.B.|}", "A.B", "")]
        public void Completes_Members(string value, string parents, string partial)
        {
            var before = Header + "<A T=\"" + value.Substring(0, value.IndexOf('|'));
            var text = before + value.Substring(value.IndexOf('|') + 1) + "\"/></Window>";
            var result = XamlBindingPaths.GetCompletion(XamlDocument.Parse(text), before.Length);

            Assert.NotNull(result);
            Assert.Equal("App.ViewModels.Main", result.RootTypeName);
            Assert.Equal(parents, string.Join(".", result.Parents.Select(p => p.Name + p.Suffix)));
            Assert.Equal(partial, before.Substring(result.Start));
            Assert.Equal(parents.Length == 0, result.IsFirstSegment);
        }

        [Theory]
        [InlineData("{Bind|")]
        [InlineData("{Binding Name, |}")]
        [InlineData("{Binding Name, Mode=On|}")]
        [InlineData("{Binding #Na|}")]
        [InlineData("{Binding $par|}")]
        [InlineData("{Binding Items[Na|}")]
        [InlineData("{StaticResource Na|}")]
        public void Completes_Nothing_Outside_A_Member(string value)
        {
            var before = Header + "<A T=\"" + value.Substring(0, value.IndexOf('|'));
            var text = before + value.Substring(value.IndexOf('|') + 1) + "\"/></Window>";
            Assert.Null(XamlBindingPaths.GetCompletion(XamlDocument.Parse(text), before.Length));
        }

        [Fact]
        public void Completes_From_A_Named_Element()
        {
            var before = Header + "<Slider x:Name=\"S\"/><A T=\"{Binding #S.";
            var result = XamlBindingPaths.GetCompletion(XamlDocument.Parse(before + "}\"/></Window>"), before.Length, typeSource: new FakeTypes());
            Assert.Equal("Avalonia.Controls.Slider", result.RootTypeName);
            Assert.Empty(result.Parents);
            Assert.False(result.IsFirstSegment);
        }

        [Theory]
        [InlineData("Nmae", "Name")]
        [InlineData("name", "Name")]
        [InlineData("SaveComand", "SaveCommand")]
        [InlineData("Xyz", null)]
        public void Suggests_Close_Names(string typed, string expected) =>
            Assert.Equal(expected, NameSuggester.FindClosest(typed, new[] { "Id", "Name", "SaveCommand", "Items" }));

        [Fact]
        public void Classifies_Without_Metadata_Through_The_Type_Source()
        {
            var text = Header.Replace("x:DataType", "x:Class=\"App.Main\" x:DataType") + "<Button Click=\"Save\" Content=\"Save\"/></Window>";
            var document = XamlDocument.Parse(text);
            var target = XamlNavigationClassifier.Classify(document, text.IndexOf("Save"), typeSource: new FakeTypes());
            Assert.Equal(XamlNavigationKind.EventHandler, target.Kind);
            Assert.Equal("Avalonia.Controls.Button", target.EventOwnerTypeName);
            Assert.Null(XamlNavigationClassifier.Classify(document, text.LastIndexOf("Save"), typeSource: new FakeTypes()));
        }

        [Fact]
        public void Classifies_Binding_Elements_And_ElementName()
        {
            var text = Header + "<Slider x:Name=\"S\"/><Binding Path=\"Child.Name\"/><A T=\"{Binding Value, ElementName=S}\"/></Window>";
            var document = XamlDocument.Parse(text);
            var name = XamlNavigationClassifier.Classify(document, text.IndexOf("Name\"/><A"));
            Assert.Equal(XamlNavigationKind.BindingPath, name.Kind);
            Assert.Equal("App.ViewModels.Main", name.DataTypeName);
            Assert.Equal(1, name.PathIndex);
            var value = XamlNavigationClassifier.Classify(document, text.IndexOf("Value,"), typeSource: new FakeTypes());
            Assert.Equal("Avalonia.Controls.Slider", value.DataTypeName);
        }
    }

    public class XamlRenameTests
    {
        [Fact]
        public void Renames_An_Element_Name_Everywhere()
        {
            const string text =
                "<Window xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"><Style Selector=\"Button#Save:pointerover, Button#SaveAll\"/>" +
                "<Button x:Name=\"Save\" Content=\"Save\"/><A T=\"{Binding #Save.Tag}\" U=\"{Binding Tag, ElementName=Save}\" V=\"{x:Reference Save}\"/></Window>";
            var edits = XamlRename.FindElementNameUsages(XamlDocument.Parse(text), "Save").Select(p => new XamlTextEdit(p, 4, "Ok"));
            Assert.Equal(
                "<Window xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"><Style Selector=\"Button#Ok:pointerover, Button#SaveAll\"/>" +
                "<Button x:Name=\"Ok\" Content=\"Save\"/><A T=\"{Binding #Ok.Tag}\" U=\"{Binding Tag, ElementName=Ok}\" V=\"{x:Reference Ok}\"/></Window>",
                XamlRename.Apply(text, edits));
        }

        [Fact]
        public void Finds_The_Matching_End_Tag_Position()
        {
            const string text = "<c:Card><c:Card.Header>x</c:Card.Header></c:Card>";
            var position = text.IndexOf("Header");
            Assert.Equal(text.LastIndexOf("Header"), XamlRename.FindInEndTag(XamlDocument.Parse(text), position));
        }
    }

    public class XamlFormatterTests
    {
        private static string Format(string text, XamlFormatOptions options = null, int start = 0, int end = int.MaxValue)
        {
            options ??= new XamlFormatOptions();
            var edits = XamlFormatter.GetEdits(XamlDocument.Parse(text), options, start, end);
            var result = XamlRename.Apply(text, edits);

            if (start == 0 && end == int.MaxValue)
            {
                Assert.Empty(XamlFormatter.GetEdits(XamlDocument.Parse(result), options)); // formatting again changes nothing
            }

            return result;
        }

        [Fact]
        public void Indents_Elements_Comments_And_End_Tags() => Assert.Equal(
            "<A>\n    <!-- c -->\n\n    <B>\n        <C />\n    </B>\n</A>\n",
            Format("<A>\n<!-- c -->\n  \n  <B>\n  <C />\n      </B>\n  </A>\n"));

        [Fact]
        public void Aligns_Attributes_And_Pulls_Up_The_Closing_Bracket() => Assert.Equal(
            "<A x=\"1\"\n   y=\"2\">\n    <B\n        z=\"3\" />\n</A>",
            Format("<A x=\"1\"\n  y=\"2\"\n  >\n<B\n z=\"3\"\n/>\n</A>"));

        [Fact]
        public void Wraps_Only_Long_Tags()
        {
            var options = new XamlFormatOptions { MaxLineLength = 20 };
            Assert.Equal("<A x=\"1\" y=\"2\"/>", Format("<A  x=\"1\"   y=\"2\"/>", options).Replace(" />", "/>"));
            Assert.Equal("<A x=\"12345678\"\n   y=\"12345678\"/>", Format("<A x=\"12345678\" y=\"12345678\"/>", options));
        }

        [Fact]
        public void Puts_One_Attribute_Per_Line() => Assert.Equal(
            "<A>\n    <B x=\"1\"\n       y=\"2\" />\n    <C x=\"1\" />\n</A>",
            Format("<A>\n<B x=\"1\" y=\"2\" />\n<C x=\"1\" />\n</A>", new XamlFormatOptions { AttributeLayout = XamlAttributeLayout.OnePerLine }));

        [Fact]
        public void Sorts_Only_Names_Namespaces_And_Attached_Properties() => Assert.Equal(
            "<A x:Class=\"c\" xmlns=\"n\" xmlns:x=\"m\" x:Name=\"a\" Grid.Row=\"1\" Value=\"1\" Maximum=\"2\" d:W=\"1\"/>",
            Format("<A Value=\"1\" d:W=\"1\" Grid.Row=\"1\" Maximum=\"2\" x:Name=\"a\" xmlns=\"n\" xmlns:x=\"m\" x:Class=\"c\"/>", new XamlFormatOptions { SortAttributes = true }));

        [Theory]
        [InlineData("<A>\n    <T>Hello\n  <Run x=\"1\"   y=\"2\"/>\n     <Run/> world</T>\n</A>")]
        [InlineData("<A xml:space=\"preserve\">\n  <B/>\n </A>")]
        [InlineData("<A>\n    <!-- a\n b -->\n    <B x=\"1\n  2\"/>\n</A>")]
        [InlineData("<A><![CDATA[ <x>\n ]]>\n  <B/></A>")]
        public void Leaves_Content_Alone(string text) => Assert.Equal(text, Format(text));

        [Fact]
        public void Uses_Tabs_And_Keeps_Windows_Newlines() => Assert.Equal(
            "<A>\r\n\t<B>\r\n\t\t<C/>\r\n\t</B>\r\n</A>",
            Format("<A>\r\n<B>\r\n<C/>\r\n</B>\r\n</A>", new XamlFormatOptions { UseTabs = true }));

        [Fact]
        public void Formats_Only_The_Selection()
        {
            const string text = "<A>\n<B/>\n<C/>\n<D/>\n</A>";
            var c = text.IndexOf("<C/>");
            Assert.Equal("<A>\n<B/>\n    <C/>\n<D/>\n</A>", Format(text, null, c + 1, c + 2));
        }

        [Fact]
        public void Refuses_Broken_Xml() =>
            Assert.Null(XamlFormatter.GetEdits(XamlDocument.Parse("<A><B></A>"), new XamlFormatOptions()));
    }
}
