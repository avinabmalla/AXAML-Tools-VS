using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Ide.CompletionEngine.Navigation;
using AvaloniaVS.IntelliSense;
using AvaloniaVS.Navigation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace AvaloniaVS.Tests
{
    /// <summary>A C# project on disk (paths matter to the code under test) with one view and its view model.</summary>
    public sealed class RoslynFeatureTests : IDisposable
    {
        private const string Library = @"
[assembly: Avalonia.Metadata.XmlnsDefinition(""https://github.com/avaloniaui"", ""Avalonia.Controls"")]
namespace Avalonia.Metadata { public class XmlnsDefinitionAttribute : System.Attribute { public XmlnsDefinitionAttribute(string a, string b) { } } }
namespace Avalonia.Controls {
  public class Control { public object Tag { get; set; } public object DataContext { get; set; } }
  public class Window : Control { }
  public class TextBlock : Control { public string Text { get; set; } }
  public class Button : Control { public System.Windows.Input.ICommand Command { get; set; } public object Content { get; set; } public event System.EventHandler Click; }
}
namespace System.Windows.Input { public interface ICommand { } }
namespace CommunityToolkit.Mvvm.ComponentModel { public class ObservableObject { } public class ObservablePropertyAttribute : System.Attribute { } }
namespace CommunityToolkit.Mvvm.Input { public class RelayCommandAttribute : System.Attribute { } }";

        private const string ViewModel = @"using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace App
{
    public class Item
    {
        public string Name { get; set; }
    }

    public partial class MainViewModel : ObservableObject
    {
        [ObservableProperty]
        private string _title;

        public Item Child { get; set; }

        public List<Item> Items { get; set; }

        public object Anything { get; set; }

        public string Name { get; set; }

        [RelayCommand]
        private void SaveAsync()
        {
            Title = Name + nameof(Title);
        }

        partial void OnTitleChanged(string value)
        {
        }
    }
}";

        private const string Generated = @"namespace App
{
    partial class MainViewModel
    {
        public string Title { get => _title; set => _title = value; }
        partial void OnTitleChanged(string value);
        public System.Windows.Input.ICommand SaveCommand => null;
    }
    partial class MainWindow
    {
        internal Avalonia.Controls.Button Ok;
    }
}";

        private const string CodeBehind = @"namespace App
{
    public partial class MainWindow : Avalonia.Controls.Window
    {
        private void OnOk(object sender, System.EventArgs e)
        {
            Ok.Tag = 1;
        }
    }
}";

        private readonly string _folder = Path.Combine(Path.GetTempPath(), "AxamlToolsTests", Guid.NewGuid().ToString("N"));
        private readonly AdhocWorkspace _workspace = new AdhocWorkspace();
        private readonly string _xamlPath;
        private Solution _solution;

        public RoslynFeatureTests()
        {
            Directory.CreateDirectory(Path.Combine(_folder, "obj"));
            _xamlPath = Path.Combine(_folder, "MainWindow.axaml");
            var id = ProjectId.CreateNewId();
            _solution = _workspace.CurrentSolution.AddProject(ProjectInfo.Create(
                id, VersionStamp.Default, "App", "App", LanguageNames.CSharp, Path.Combine(_folder, "App.csproj"),
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) }));
            Add(id, "Library.cs", Library);
            Add(id, "MainViewModel.cs", ViewModel);
            Add(id, "MainWindow.axaml.cs", CodeBehind);
            Add(id, @"obj\Generated.g.cs", Generated);
        }

        public void Dispose()
        {
            _workspace.Dispose();
            Directory.Delete(_folder, recursive: true);
        }

        [Fact]
        public async Task The_Test_Code_Compiles()
        {
            var context = await CreateContextAsync("");
            Assert.Empty(context.Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        }

        [Theory]
        [InlineData("{Binding Title}", null)]
        [InlineData("{Binding SaveCommand}", null)]
        [InlineData("{Binding Child.Name.Length}", null)]
        [InlineData("{Binding Items[0].Name}", null)]
        [InlineData("{Binding Anything.Whatever}", null)]
        [InlineData("{Binding $parent[Window].DataContext.Whatever}", null)]
        [InlineData("{Binding Tilte}", "Tilte > Title")]
        [InlineData("{Binding Child.Nmae}", "Nmae > Name")]
        [InlineData("{Binding Items[0].Zzz}", "Zzz > ")]
        [InlineData("{Binding $parent[Window].Tga}", "Tga > Tag")]
        public async Task Finds_Wrong_Binding_Paths(string binding, string expected)
        {
            var context = await CreateContextAsync($"<TextBlock Text=\"{binding}\"/>");
            var problems = BindingPathTagger.Check(context, Document, compiledByDefault: true, CancellationToken.None);
            Assert.Equal(expected is null ? Array.Empty<string>() : new[] { expected }, problems.Select(p => $"{p.MemberName} > {p.Suggestion}"));
        }

        [Fact]
        public async Task Knows_Generated_Members_Before_The_Generator_Runs()
        {
            _solution = _solution.RemoveDocument(Find("Generated.g.cs").Id);
            var context = await CreateContextAsync("");
            var names = BindableMembers.GetAll(context.GetType("App.MainViewModel")).Select(m => m.Name);
            Assert.Equal(new[] { "Anything", "Child", "Items", "Name", "SaveCommand", "Title" }, names);
        }

        [Fact]
        public async Task Renames_A_Property_Only_Where_It_Is_Used()
        {
            var (code, xaml) = await RenameAsync(
                "<TextBlock Text=\"{Binding Name}\" Tag=\"{Binding Child.Name}\"/><TextBlock Text=\"Name\" Tag=\"{Binding !Name}\"/>",
                "App.MainViewModel", "Name", "FullName");
            Assert.Equal("<TextBlock Text=\"{Binding FullName}\" Tag=\"{Binding Child.Name}\"/><TextBlock Text=\"Name\" Tag=\"{Binding !FullName}\"/>", xaml);
            Assert.Equal(ViewModel.Replace("public string Name { get; set; }\r\n\r\n        [Relay", "public string FullName { get; set; }\r\n\r\n        [Relay").Replace("Title = Name", "Title = FullName"), code["MainViewModel.cs"]);
        }

        [Fact]
        public async Task Warns_About_Bindings_Whose_Type_Is_Inferred_Instead_Of_Renaming_Them()
        {
            var context = await CreateContextAsync(
                "<TextBlock Text=\"{Binding Name}\"/><ItemsControl.ItemTemplate><DataTemplate><TextBlock Text=\"{Binding Name}\"/></DataTemplate></ItemsControl.ItemTemplate>");
            var symbol = context.GetType("App.MainViewModel").GetMembers("Name").Single();
            var plan = await XamlRenameService.CreateMemberPlanAsync(null, _solution, symbol, new Dictionary<string, string>(), CancellationToken.None);
            Assert.Equal(Xaml.IndexOf("Name}"), Assert.Single(Assert.Single(plan.Xaml).Positions));
            Assert.StartsWith("1 other binding(s)", plan.Warning);
        }

        [Theory]
        [InlineData("_title")]
        [InlineData("Title")]
        public async Task Renames_A_Generated_Property_And_Its_Field(string from)
        {
            var (code, xaml) = await RenameAsync("<TextBlock Text=\"{Binding Title}\"/>", "App.MainViewModel", from, "Heading");
            Assert.Equal("<TextBlock Text=\"{Binding Heading}\"/>", xaml);
            Assert.Equal(ViewModel.Replace("_title", "_heading").Replace("Title", "Heading"), code["MainViewModel.cs"]);
        }

        [Fact]
        public async Task Renames_A_Command_And_Its_Method()
        {
            var (code, xaml) = await RenameAsync("<Button Command=\"{Binding SaveCommand}\"/>", "App.MainViewModel", "SaveAsync", "StoreCommand");
            Assert.Equal("<Button Command=\"{Binding StoreCommand}\"/>", xaml);
            Assert.Equal(ViewModel.Replace("SaveAsync", "StoreAsync"), code["MainViewModel.cs"]);
        }

        [Fact]
        public async Task Renames_An_Event_Handler()
        {
            var (code, xaml) = await RenameAsync("<Button Click=\"OnOk\" Content=\"OnOk\"/>", "App.MainWindow", "OnOk", "OnAccept");
            Assert.Equal("<Button Click=\"OnAccept\" Content=\"OnOk\"/>", xaml);
            Assert.Equal(CodeBehind.Replace("OnOk", "OnAccept"), code["MainWindow.axaml.cs"]);
        }

        [Fact]
        public async Task Renames_An_Element()
        {
            var context = await CreateContextAsync("<Button x:Name=\"Ok\"/><TextBlock Tag=\"{Binding #Ok.Tag}\"/>");
            var plan = XamlRenameService.CreateElementNamePlan(context, _xamlPath, Xaml, "Ok", "App.MainWindow");
            Assert.NotNull(XamlRenameService.Validate(plan, "Tag"));
            Assert.NotNull(XamlRenameService.Validate(plan, "1x"));
            Assert.Null(XamlRenameService.Validate(plan, "Accept"));

            var (code, xaml) = await ApplyAsync(plan, "Accept");
            Assert.Equal("<Button x:Name=\"Accept\"/><TextBlock Tag=\"{Binding #Accept.Tag}\"/>", xaml);
            Assert.Equal(CodeBehind.Replace("Ok.Tag", "Accept.Tag"), code["MainWindow.axaml.cs"]);
        }

        [Fact]
        public async Task Does_Not_Rename_Library_Members()
        {
            var context = await CreateContextAsync("<TextBlock Text=\"{Binding Name.Length}\"/>");
            var length = context.Compilation.GetSpecialType(SpecialType.System_String).GetMembers("Length").Single();
            Assert.Null(await XamlRenameService.CreateMemberPlanAsync(null, _solution, length, new Dictionary<string, string>(), CancellationToken.None));
        }

        [Theory]
        [InlineData("<TextBlock Text=\"{Binding Fresh}\"/>", "        [ObservableProperty]\r\n        private string _fresh;\r\n")]
        [InlineData("<Button Command=\"{Binding FreshCommand}\"/>", "        [RelayCommand]\r\n        private void Fresh()\r\n")]
        [InlineData("<TextBlock Text=\"{Binding Child.Fresh}\"/>", "        public string Fresh { get; set; }\r\n")]
        public async Task Creates_Missing_Members(string body, string expected)
        {
            var context = await CreateContextAsync(body);
            var problem = Assert.Single(BindingPathTagger.Check(context, Document, compiledByDefault: true, CancellationToken.None));
            Assert.True(problem.CanCreate);
            var changed = await BindingMemberGenerator.AddMemberAsync(context, problem, CancellationToken.None);
            var text = (await Find("MainViewModel.cs", changed).GetTextAsync()).ToString();
            Assert.Contains(expected, text);
            Assert.DoesNotContain("global::", text);
        }

        private string Xaml { get; set; }

        private XamlDocument Document => XamlDocument.Parse(Xaml);

        private const string Header =
            "<Window xmlns=\"https://github.com/avaloniaui\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:vm=\"using:App\" x:Class=\"App.MainWindow\" x:DataType=\"vm:MainViewModel\">";

        private async Task<XamlRoslynContext> CreateContextAsync(string body)
        {
            Xaml = Header + body + "</Window>";
            File.WriteAllText(_xamlPath, Xaml);
            return await XamlRoslynContext.CreateAsync(null, _solution, _xamlPath, CancellationToken.None);
        }

        private async Task<(Dictionary<string, string> Code, string Xaml)> RenameAsync(string body, string type, string member, string newName)
        {
            var context = await CreateContextAsync(body);
            var symbol = context.GetType(type).GetMembers(member).First();
            var plan = await XamlRenameService.CreateMemberPlanAsync(null, _solution, symbol, new Dictionary<string, string>(), CancellationToken.None);
            Assert.NotNull(plan);
            Assert.Null(XamlRenameService.Validate(plan, newName));
            return await ApplyAsync(plan, newName);
        }

        private static async Task<(Dictionary<string, string> Code, string Xaml)> ApplyAsync(RenamePlan plan, string newName)
        {
            var renamed = await XamlRenameService.RenameInCodeAsync(plan, newName, CancellationToken.None);
            var code = new Dictionary<string, string>();
            foreach (var document in renamed.Projects.Single().Documents)
            {
                code[document.Name] = (await document.GetTextAsync()).ToString();
            }

            var (_, text, positions) = Assert.Single(plan.Xaml);
            var xaml = XamlRename.Apply(text, positions.Select(p => new XamlTextEdit(p, plan.OldName.Length, newName)));
            return (code, xaml.Substring(Header.Length, xaml.Length - Header.Length - "</Window>".Length));
        }

        private void Add(ProjectId project, string name, string text)
        {
            text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            var path = Path.Combine(_folder, name);
            File.WriteAllText(path, text);
            _solution = _solution.AddDocument(DocumentId.CreateNewId(project), Path.GetFileName(name), SourceText.From(text), filePath: path);
        }

        private Document Find(string name, Solution solution = null) =>
            (solution ?? _solution).Projects.Single().Documents.Single(d => d.Name == name);
    }
}
