#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false
#:property Nullable=disable
// For test_36b: the app's own StatDays with numbers it would take days to send, on the folder this is started in. Prints JSON.
//   dotnet run stat_days.cs -- "Roblox Account Manager.dll"
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

string Dll = args[0];
AssemblyLoadContext.Default.Resolving += (Context, Name) => File.Exists(Path.Combine(Path.GetDirectoryName(Dll), Name.Name + ".dll")) ? Context.LoadFromAssemblyPath(Path.Combine(Path.GetDirectoryName(Dll), Name.Name + ".dll")) : null;

const BindingFlags Any = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
Type Days = AssemblyLoadContext.Default.LoadFromAssemblyPath(Dll).GetType("RBX_Alt_Manager.Nexus.StatDays");
string Folder = (string)Days.GetField("Folder", Any).GetValue(null);
object Do(string Name, params object[] With) => Days.GetMethods(Any).Single(Each => Each.Name == Name && Each.GetParameters().Length == With.Length).Invoke(null, With);
void Add(params (string, string, double)[] Numbers) => Do("Add", Numbers.ToList());
int Kept(string Account) => (((HashSet<string> Accounts, List<string> Names))Do("Kept", (object)new[] { Account })).Names.Count;
string Written() { Thread.Sleep(300); return Directory.Exists(Folder) ? string.Concat(Directory.GetFiles(Folder).Select(File.ReadAllText)) : ""; }

if (Directory.Exists(Folder)) Directory.Delete(Folder, true);

// What a stranger may leave: a file for today that names 2000 numbers and has none of them
Directory.CreateDirectory(Folder);
File.WriteAllLines(Path.Combine(Folder, DateTime.UtcNow.ToString("yyyy-MM-dd") + ".txt"), Enumerable.Range(0, 2000).Select(i => $"+{i} {{\"Of\":\"{i / 30}/\",\"Name\":\"n{i}\"}}"));

// 30 names, and later 30 others: a script that was changed
long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 600;
string Batch(int From, long Step) => string.Concat(Enumerable.Range(From, 30).Select(i => $"+{i} {{\"Of\":\"new/\",\"Name\":\"n{i}\"}}\n")) + Step + string.Concat(Enumerable.Range(From, 30).Select(i => $" {i}=7")) + " .\n";
File.WriteAllText(Path.Combine(Folder, DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd") + ".txt"), Batch(100, Now - 9) + Batch(200, Now - 8));

while (!(bool)Do("Ready")) Thread.Sleep(50);

Add(("me/", "Gold", 1));
int Room = Kept("me/"), Renamed = Enumerable.Range(200, 30).Count(i => Do("Of", "new/", $"n{i}", 20) is double[] Points && Points.Contains(7));

// 30 new names each time, a thousand in all
for (int i = 0; i < 34; i++) Add(Enumerable.Range(0, 30).Select(j => ("bad/", $"Made up {i} {j}", 1d)).ToArray());
Add(("me/", "Wood", 2));

string Text = Written();
string[] Names = { "=1", " =1", "\t+1", "\u00a0-1", "\u200b@1", "＝1", "＋1", "－1", "＠1", "a\tb", "a\"b", "a;b", "a,b", "Fine-1", "5" };

Add(Names.Select(Name => ("csv/", Name, 1d)).ToArray());

string Table = (string)Do("Table", new List<(string, string)> { ("csv/", "=me") }, (Func<string, string>)(Name => Name));

Console.WriteLine(JsonSerializer.Serialize(new { Room, Renamed, MadeUp = Text.Split("Made up").Length - 1, Bad = Kept("bad/"), Others = Text.Contains("Wood"), Head = Table.Split("\r\n")[0], Row = Table.Split("\r\n")[1] }));
Directory.Delete(Folder, true);
