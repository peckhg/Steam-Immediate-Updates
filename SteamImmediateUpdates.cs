// Steam Immediate Updates - independent Windows utility, .NET Framework 4.8.
// Build in a Developer Command Prompt with
// csc /nologo /target:winexe /optimize+ /out:SteamImmediateUpdates.exe SteamImmediateUpdates.cs
// Steam appinfo v42 index layout: https://github.com/xPaw/SteamAppInfo
// Per-game setting: https://steamcommunity.com/discussions/forum/1/4299322040762075107/?ctp=2
// No network calls. Only the scheduled updates action can restart Steam, after confirmation.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace LocalSteamPreferences
{
    internal sealed class Entry
    {
        internal uint Id;
        internal string PathName, Name;
        internal int Before, After, Position;
        internal bool Demo;
        internal int DelayAt, TypeAt;
        internal string Delay, DownloadType, Target;
        internal long Remaining;
        internal bool InQueue;
        internal bool Scheduled { get { return !String.IsNullOrEmpty(Delay); } }
        internal string Drive { get { return Path.GetPathRoot(PathName); } }
        internal static string Label(int m)
        {
            return new [] { "Steam default", "On launch", "Immediately", "Steam decides" }[m];
        }
    }

    internal sealed class Plan
    {
        internal List<Entry> Changes = new List<Entry>();
        internal List<Entry> Scheduled = new List<Entry>();
        internal List<string> Warnings = new List<string>();
        internal int Libraries, Installed, Already, Excluded, Demos, Incomplete, NotRestored;
        internal bool Restore;
    }

    internal static class SteamFiles
    {
        static string TryRegistry(string key, string value)
        {
            try { return Convert.ToString(Registry.GetValue(key,value,null)); }
            catch(System.Security.SecurityException) { return null; }
            catch(UnauthorizedAccessException) { return null; }
            catch(IOException) { return null; }
        }

        internal static string Root()
        {
            string[] roots = {
                TryRegistry(@"HKEY_CURRENT_USER\Software\Valve\Steam","SteamPath"),
                TryRegistry(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam","InstallPath"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
            };
            foreach(string item in roots)
                if (!String.IsNullOrEmpty(item) && File.Exists(Path.Combine(item,"steamapps","libraryfolders.vdf")))
                    return Path.GetFullPath(item);
            throw new IOException("Steam's library list could not be found. Open Steam once, then exit it and try again.");
        }

        internal static bool Running()
        {
            foreach (string name in new []{"steam","steamwebhelper"})
            {
                var processes = Process.GetProcessesByName(name);
                foreach (var process in processes) process.Dispose();
                if (processes.Length > 0) return true;
            }
            return false;
        }

        static void RegularFile(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Skipped a linked file or folder: " + path);
        }

        // Read only the game ID and product category from local Steam metadata.
        static Dictionary<uint,uint> ProductTypes(string root)
        {
            var result = new Dictionary<uint,uint>();
            string folder = Path.Combine(root,"appcache","appinfo");
            if (!Directory.Exists(folder)) throw new IOException("Steam's app information is unavailable. This utility requires the Windows Steam client with appinfo format 42.");
            foreach (string file in Directory.GetFiles(folder,"appinfo_??.vdf"))
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadUInt32()!=0x0756442a) throw new InvalidDataException("Unrecognized Steam app information format. No settings changed.");
                    stream.Position=16;
                    uint count=reader.ReadUInt32();
                    long end=44L+reader.ReadUInt32();
                    if (end>stream.Length || count>1000000) throw new InvalidDataException("Incomplete Steam app information. Please rescan.");
                    long p=44;
                    for (int i=0; i<count; ++i)
                    {
                        if (p+16>end) throw new InvalidDataException("Invalid Steam app index.");
                        stream.Position=p;
                        uint id=reader.ReadUInt32();
                        stream.Position=p+12;
                        uint size=reader.ReadUInt32();
                        if (size>=41 && p+16+size<=end)
                        {
                            stream.Position=p+53;
                            result[id]=reader.ReadUInt32();
                        }
                        p+=16+size;
                    }
                    if (p!=end) throw new InvalidDataException("Steam updated its app index. Please rescan.");
                }
            }
            if (result.Count==0) throw new InvalidDataException("Steam's game list is not available.");
            return result;
        }

        static readonly Regex Field = new Regex("(?m)^[ \\t]*\"(appid|name|StateFlags|AutoUpdateBehavior|DownloadType|ScheduledAutoUpdate|BytesToDownload|BytesDownloaded|BytesToStage|BytesStaged|TargetBuildID|UpdateResult)\"[ \\t]+\"([^\"\\r\\n]*)\"[ \\t]*\\r?$",RegexOptions.CultureInvariant);
        static readonly Encoding Utf = new UTF8Encoding(false,true);

        static long Number(Dictionary<string,Group> fields,string key)
        {
            long value;
            if (!fields.ContainsKey(key)) return 0;
            if(!Int64.TryParse(fields[key].Value,out value) || value<0)
                throw new InvalidDataException("Invalid "+key+" value.");
            return value;
        }

        internal static Entry Parse(Stream stream, string file, uint id, bool demo)
        {
            if (stream.Length<10 || stream.Length>16777216) throw new InvalidDataException("Unexpected file length.");
            stream.Position=0;
            byte[] bytes = new byte[(int)stream.Length];
            int n=0;
            while(n<bytes.Length)
            {
                int got=stream.Read(bytes,n,bytes.Length-n);
                if (got==0) throw new EndOfStreamException();
                n+=got;
            }
            string body=Utf.GetString(bytes);
            if (!Regex.IsMatch(body,"^\\uFEFF?\\s*\"AppState\"\\s*\\{") || !body.TrimEnd().EndsWith("}"))
                throw new InvalidDataException("Invalid Steam app state.");
            // Look only in the outer AppState block, before any nested records.
            int pos=body.IndexOf('{');
            int next=body.IndexOf('{',pos+1);
            var fields=new Dictionary<string,Group>();
            foreach(Match m in Field.Matches(next<0 ? body : body.Substring(0,next)))
                fields.Add(m.Groups[1].Value,m.Groups[2]);
            if (!fields.ContainsKey("appid") || fields["appid"].Value!=id.ToString() || !fields.ContainsKey("StateFlags"))
                throw new InvalidDataException("Unexpected app ID or install status.");
            uint flags=UInt32.Parse(fields["StateFlags"].Value);
            if ((flags & 4)==0 || (flags & (1|2048|32768))!=0) return null;
            if (!fields.ContainsKey("AutoUpdateBehavior") || !Regex.IsMatch(fields["AutoUpdateBehavior"].Value,"^[0-3]$"))
                throw new InvalidDataException("Missing or unknown update preference.");
            Group pref=fields["AutoUpdateBehavior"];
            int offset=Utf.GetByteCount(body.Substring(0,pref.Index));
            if (bytes[offset]!=pref.Value[0]) throw new InvalidDataException("Could not locate the update preference.");
            var item=new Entry { Id=id, PathName=file, Name=fields.ContainsKey("name") ? fields["name"].Value : "App "+id,
                Before=pref.Value[0]-'0', After=2, Position=offset, Demo=demo };
            // A timestamp alone is not a pending patch. Installed, current games can keep old dates.
            if ((flags & 2)==0 || (flags & 512)!=0) return item;
            item.DownloadType=fields.ContainsKey("DownloadType") ? fields["DownloadType"].Value : "";
            item.Target=fields.ContainsKey("TargetBuildID") ? fields["TargetBuildID"].Value : "";
            item.Remaining=Math.Max(0L,Number(fields,"BytesToDownload")-Number(fields,"BytesDownloaded"));
            long delay=Number(fields,"ScheduledAutoUpdate");
            item.InQueue=(flags & (8|256))!=0 || (delay==0 && item.DownloadType=="4");
            // 6 = fully installed + update required. Skip partial, active, failed, paused and on-launch items.
            if(flags!=6 || item.Before==1 || delay==0 || item.InQueue || Number(fields,"UpdateResult")!=0) return item;
            if(item.Remaining==0 && Number(fields,"BytesToStage")<=Number(fields,"BytesStaged") &&
               Number(fields,"TargetBuildID")==0) return item;
            if(!Regex.IsMatch(item.DownloadType,"^[012]$") || !Regex.IsMatch(fields["ScheduledAutoUpdate"].Value,"^[0-9]{1,10}$"))
                return item;
            item.Delay=fields["ScheduledAutoUpdate"].Value;
            item.DelayAt=Utf.GetByteCount(body.Substring(0,fields["ScheduledAutoUpdate"].Index-1));
            item.TypeAt=Utf.GetByteCount(body.Substring(0,fields["DownloadType"].Index));
            return item;
        }

        internal static Plan Scan(string root, bool demos, Dictionary<uint,int> undo)
        {
            var result=new Plan { Restore=undo!=null };
            var types=ProductTypes(root);
            var dirs=new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(Path.Combine(root,"steamapps")) };
            string cfg=File.ReadAllText(Path.Combine(root,"steamapps","libraryfolders.vdf"));
            foreach(Match m in Regex.Matches(cfg,"(?m)^\\s*\"path\"\\s+\"([^\"]+)\""))
            {
                string library=m.Groups[1].Value.Replace(@"\\",@"\");
                if (!Regex.IsMatch(library,@"^[a-zA-Z]:[\\/]")) throw new IOException("A library is not on a local drive. Review Steam's storage settings.");
                dirs.Add(Path.GetFullPath(Path.Combine(library,"steamapps")));
            }
            var seen=new HashSet<uint>();
            foreach(string dir in dirs)
            {
                if (!Directory.Exists(dir)) { result.Warnings.Add("Unavailable library: "+dir); continue; }
                RegularFile(dir);
                result.Libraries++;
                foreach (string file in Directory.GetFiles(dir,"appmanifest_*.acf"))
                {
                    Match m=Regex.Match(Path.GetFileName(file),@"^appmanifest_([0-9]+)\.acf$",RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    uint id=UInt32.Parse(m.Groups[1].Value);
                    if (undo!=null && !undo.ContainsKey(id)) continue;
                    uint kind;
                    if (!types.TryGetValue(id,out kind)) { result.Warnings.Add("Unknown Steam category for app "+id); continue; }
                    if (kind!=1 && kind!=8) { result.Excluded++; continue; }
                    if (kind==8 && !demos && undo==null) { result.Demos++; continue; }
                    if (!seen.Add(id)) throw new IOException("Duplicate installation for app "+id+". Resolve it in Steam before applying changes.");
                    try
                    {
                        RegularFile(file);
                        Entry entry;
                        using (var s=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                            entry=Parse(s,file,id,kind==8);
                        if (entry==null) { result.Incomplete++; continue; }
                        result.Installed++;
                        if(entry.Scheduled) result.Scheduled.Add(entry);
                        if (undo!=null)
                        {
                            if (entry.Before!=2) continue;
                            entry.After=undo[id];
                        }
                        if (entry.Before==entry.After) { result.Already++; continue; }
                        result.Changes.Add(entry);
                    }
                    catch (Exception ex) { result.Warnings.Add(Path.GetFileName(file)+" - "+ex.Message); }
                }
            }
            result.Changes.Sort((a,b)=>String.Compare(a.Name,b.Name,StringComparison.CurrentCultureIgnoreCase));
            result.Scheduled.Sort((a,b)=>String.Compare(a.Name,b.Name,StringComparison.CurrentCultureIgnoreCase));
            if (undo!=null) result.NotRestored=undo.Count-result.Changes.Count;
            return result;
        }

        // Steam's Windows client saved its manually queued downloads with DownloadType 4
        // and ScheduledAutoUpdate 0. These are one-time fields, independent of AutoUpdateBehavior.
        static void SetQueueFields(FileStream file,Entry entry,bool original)
        {
            // The quoted value shrinks. Pad the separator instead of shifting any later bytes.
            string value=original ? "\""+entry.Delay+"\"" : new string(' ',entry.Delay.Length-1)+"\"0\"";
            byte[] replacement=Encoding.ASCII.GetBytes(value);
            file.Position=entry.DelayAt;
            file.Write(replacement,0,replacement.Length);
            file.Position=entry.TypeAt;
            file.WriteByte(original ? (byte)entry.DownloadType[0] : (byte)'4');
            file.Flush(true);
            file.Position=entry.DelayAt;
            foreach(byte b in replacement)
                if (file.ReadByte()!=b) throw new IOException("Schedule verification failed for "+entry.Name);
            file.Position=entry.TypeAt;
            if(file.ReadByte()!=(original ? entry.DownloadType[0] : '4')) throw new IOException("Priority verification failed for "+entry.Name);
            Entry check=Parse(file,entry.PathName,entry.Id,entry.Demo);
            if(check==null || check.Before!=entry.Before || check.Target!=entry.Target ||
                (original ? check.Delay!=entry.Delay : !check.InQueue))
                throw new IOException("Could not verify the queue for "+entry.Name);
        }

        internal static List<Entry> QueueNow(IEnumerable<Entry> approved,string folder)
        {
            CheckClosed();
            var files=new List<FileStream>();
            var items=new List<Entry>();
            int touched=0;
            try
            {
                foreach(Entry prior in approved)
                {
                    if (!prior.Scheduled || !File.Exists(prior.PathName)) continue;
                    RegularFile(prior.PathName);
                    var file=new FileStream(prior.PathName,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                    try
                    {
                        Entry now=Parse(file,prior.PathName,prior.Id,prior.Demo);
                        if(now==null || !now.Scheduled || prior.Delay!=now.Delay || prior.Name!=now.Name ||
                            prior.DownloadType!=now.DownloadType || prior.Before!=now.Before || prior.Target!=now.Target) continue;
                        items.Add(now);
                        files.Add(file);
                        file=null;
                    }
                    finally { if(file!=null) file.Dispose(); }
                }
                if(items.Count==0) return items;
                CheckClosed();
                Directory.CreateDirectory(folder);
                // Keep the original queue fields for troubleshooting, separate from preference backups.
                string log=Path.Combine(folder,"Queue-"+DateTime.Now.ToString("yyyy-MM-dd_HHmmss_fff")+".txt");
                using(var s=new FileStream(log,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    byte[] data=Utf.GetBytes("Original queue values | appid DownloadType ScheduledAutoUpdate\r\n"+
                        String.Join("\r\n",items.Select(x=>x.Id+" "+x.DownloadType+" "+x.Delay))+"\r\n");
                    s.Write(data,0,data.Length);
                    s.Flush(true);
                }
                for(int j=0;j<items.Count;j++)
                {
                    if(j%8==0) CheckClosed();
                    touched=j+1;
                    SetQueueFields(files[j],items[j],false);
                }
                CheckClosed();
                return items;
            }
            catch(Exception ex)
            {
                var failed=new List<string>();
                for(int j=touched-1;j>=0;j--)
                {
                    try { SetQueueFields(files[j],items[j],true); }
                    catch { failed.Add(items[j].Name); }
                }
                if(failed.Count>0) throw new IOException("Check the saved queue values for "+String.Join(", ",failed)+". "+ex.Message);
                throw new IOException("No queue changes kept. "+ex.Message);
            }
            finally { foreach(var f in files) f.Dispose(); }
        }

        internal static bool Playing()
        {
            string id=TryRegistry(@"HKEY_CURRENT_USER\Software\Valve\Steam","RunningAppID");
            long value;
            return Int64.TryParse(id,out value) && value!=0;
        }

        internal static void Launch(string root,bool shutdown)
        {
            string exe=Path.Combine(root,"steam.exe");
            RegularFile(exe);
            FileVersionInfo version=FileVersionInfo.GetVersionInfo(exe);
            if(version.CompanyName!="Valve Corporation" || !String.Equals(version.OriginalFilename,"steam.exe",StringComparison.OrdinalIgnoreCase))
                throw new IOException("Could not identify the Steam program in "+root+".");
            if(shutdown && Playing()) throw new IOException("Save and close the running Steam game before restarting Steam.");
            using (var p=Process.Start(new ProcessStartInfo(exe,shutdown ? "-ifrunning -shutdown" : "steam://open/downloads")
                { UseShellExecute=false, WorkingDirectory=root })) {}
        }

        const string Header = "Steam Immediate Updates | original preferences | v1";
        internal static Dictionary<uint,int> LoadBackup(string file)
        {
            string[] lines=File.ReadAllLines(file);
            if (lines.Length<2 || lines[0]!=Header) throw new InvalidDataException("Choose a backup created by this tool.");
            var map=new Dictionary<uint,int>();
            foreach (string line in lines.Skip(1))
            {
                Match m=Regex.Match(line,@"^([0-9]{1,10}) ([013])$");
                if (!m.Success) throw new InvalidDataException("The backup is invalid.");
                map.Add(UInt32.Parse(m.Groups[1].Value),Int32.Parse(m.Groups[2].Value));
            }
            return map;
        }

        static string Backup(Plan plan,string folder)
        {
            Directory.CreateDirectory(folder);
            string target=Path.Combine(folder,"Steam-settings-"+DateTime.Now.ToString("yyyy-MM-dd_HHmmss_fff")+".txt");
            using(var s=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                byte[] data=Utf.GetBytes(Header+"\r\n"+String.Join("\r\n",plan.Changes.Select(x=>x.Id+" "+x.Before))+"\r\n");
                s.Write(data,0,data.Length);
                s.Flush(true);
            }
            var saved=LoadBackup(target);
            if (plan.Changes.Any(x=>saved[x.Id]!=x.Before)) throw new IOException("Could not verify the backup.");
            return target;
        }

        static void CheckClosed()
        {
            if (Running()) throw new IOException("Steam is running. Choose Steam > Exit, wait for it to close, then rescan.");
        }
        static void SetByte(FileStream s,Entry e,int target)
        {
            s.Position=e.Position;
            s.WriteByte((byte)('0'+target));
            s.Flush();
            s.Position=e.Position;
            if(s.ReadByte()!='0'+target) throw new IOException("Could not verify the change to "+e.Name);
        }

        internal static string Apply(Plan plan,string folder)
        {
            if (plan.Changes.Count==0) throw new InvalidOperationException("There are no changes to apply.");
            CheckClosed();
            var files=new List<FileStream>();
            string saved=null;
            int touched=0;
            try
            {
                // Check and lock every target before writing anything.
                foreach(Entry e in plan.Changes)
                {
                    RegularFile(e.PathName);
                    if (e.After<0 || e.After>3 || (plan.Restore ? e.Before!=2 : e.After!=2))
                        throw new InvalidDataException("Invalid preference change.");
                    var s=new FileStream(e.PathName,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                    files.Add(s);
                    var now=Parse(s,e.PathName,e.Id,e.Demo);
                    if (now==null || now.Before!=e.Before || now.Name!=e.Name)
                        throw new IOException(e.Name+" changed after the preview. Rescan first.");
                    e.Position=now.Position;
                }
                CheckClosed();
                if (!plan.Restore) saved=Backup(plan,folder);
                CheckClosed();
                for (int j=0;j<files.Count;j++)
                {
                    if (j%32==0) CheckClosed();
                    touched=j+1;
                    SetByte(files[j],plan.Changes[j],plan.Changes[j].After);
                }
                CheckClosed();
                return saved;
            }
            catch(Exception ex)
            {
                var failures=new List<string>();
                for(int j=touched-1;j>=0;j--)
                {
                    try { SetByte(files[j],plan.Changes[j],plan.Changes[j].Before); }
                    catch { failures.Add(plan.Changes[j].Name); }
                }
                if (failures.Count>0) throw new IOException("Could not roll back: "+String.Join(", ",failures)+".\r\n"+ex.Message);
                throw new IOException("No changes kept. "+ex.Message);
            }
            finally { foreach(var s in files) s.Dispose(); }
        }
    }

    // Count only new confirmations after the request. Older log messages are not evidence.
    internal sealed class QueueWatch
    {
        readonly HashSet<uint> requested;
        readonly HashSet<uint> confirmed=new HashSet<uint>();
        readonly string path;
        readonly Stopwatch elapsed=Stopwatch.StartNew();
        long offset;
        string fragment="";
        internal int Total {get{return requested.Count;}}
        internal int Confirmed {get{return confirmed.Count;}}
        internal bool Done {get{return Confirmed==Total || elapsed.Elapsed.TotalSeconds>=120;}}
        internal QueueWatch(string root,List<Entry> items)
        {
            requested=new HashSet<uint>(items.Select(z=>z.Id));
            path=Path.Combine(root,"logs","content_log.txt");
            try {offset=new FileInfo(path).Length;} catch(IOException){} catch(UnauthorizedAccessException){}
        }
        internal void Poll()
        {
            try
            {
                using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                {
                    if(stream.Length<offset){offset=0;fragment="";}
                    stream.Position=offset;
                    byte[] next=new byte[(int)Math.Min(1024*512,stream.Length-offset)];
                    int read=stream.Read(next,0,next.Length);
                    offset+=read;
                    string[] lines=(fragment+Encoding.UTF8.GetString(next,0,read)).Split('\n');
                    fragment=lines[lines.Length-1];
                    foreach(string line in lines.Take(lines.Length-1))
                    {
                        var m=Regex.Match(line,@"\] AppID (\d+) (.*)");
                        uint id;
                        if(!m.Success || !UInt32.TryParse(m.Groups[1].Value,out id) || !requested.Contains(id)) continue;
                        string text=m.Groups[2].Value;
                        if(text.Contains("Update delayed") || text.Contains("Update Paused") || text.Contains("Priority Paused")) confirmed.Remove(id);
                        else if(text.StartsWith("update started") || text.Contains("removed from schedule (result No Error") ||
                            (text.StartsWith("state changed") && (text.Contains("Update Queued") || text.Contains("Update Running"))))
                            confirmed.Add(id);
                    }
                }
            }
            catch(IOException){} catch(UnauthorizedAccessException){}
        }
    }

    internal sealed class MainWindow : Form
    {
        readonly ListView list=new ListView();
        readonly Label count=new Label(), detail=new Label(), state=new Label();
        readonly Label schedule=new Label(), queueNote=new Label(), heading=new Label();
        readonly Button start=new Button();
        readonly Label empty=new Label {Dock=DockStyle.Fill,BackColor=Color.White,TextAlign=ContentAlignment.MiddleCenter};
        QueueWatch watch;
        bool busy;
        int ticks;
        readonly Button apply=new Button(), undo=new Button(), scan=new Button(), issues=new Button();
        readonly CheckBox demos=new CheckBox();
        readonly string backups=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Steam update backups");
        readonly Timer timer=new Timer { Interval=1200 };
        Dictionary<uint,int> restore;
        Plan plan;
        bool wasRunning;
        readonly Color navy=Color.FromArgb(21,39,60);
        readonly Color accent=Color.FromArgb(0,99,115);

        static void ButtonStyle(Button b,string text,int width)
        {
            b.Text=text;
            b.Width=width;
            b.Height=36;
            b.FlatStyle=FlatStyle.Flat;
            b.FlatAppearance.BorderColor=Color.FromArgb(184,198,207);
            b.BackColor=Color.White;
            b.Margin=new Padding(0,0,10,0);
        }

        public MainWindow()
        {
            Text="Steam Immediate Updates  2.0";
            StartPosition=FormStartPosition.CenterScreen;
            AutoScaleDimensions=new SizeF(96F,96F);
            AutoScaleMode=AutoScaleMode.Dpi;
            Font=new Font("Segoe UI",10);
            BackColor=Color.FromArgb(245,248,250);
            ForeColor=navy;
            ClientSize=new Size(842,658);
            MinimumSize=new Size(817,568);
            var grid=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,RowCount=9,Padding=new Padding(22,16,22,15) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            foreach(int h in new[]{44,90,38,28,32,0,36,49,42})
                grid.RowStyles.Add(new RowStyle(h==0?SizeType.Percent:SizeType.Absolute,h==0?100:h));
            Controls.Add(grid);
            var title=new Label {Text="Steam game updates",Font=new Font("Segoe UI",18,FontStyle.Bold),Dock=DockStyle.Fill,AutoEllipsis=true};
            grid.Controls.Add(title,0,0);
            var now=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=2,RowCount=2,BackColor=navy,Padding=new Padding(15,10,10,9) };
            now.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            now.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,245));
            now.RowStyles.Add(new RowStyle(SizeType.Absolute,28));
            now.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            schedule.Dock=DockStyle.Fill;
            schedule.Font=new Font("Segoe UI",12,FontStyle.Bold);
            schedule.ForeColor=Color.White;
            queueNote.Dock=DockStyle.Fill;
            queueNote.ForeColor=Color.FromArgb(206,226,238);
            queueNote.Font=new Font("Segoe UI",9);
            ButtonStyle(start,"Start scheduled updates",225);
            start.Font=new Font("Segoe UI",10,FontStyle.Bold);
            start.BackColor=Color.FromArgb(148,238,220);
            start.ForeColor=navy;
            start.FlatAppearance.BorderSize=0;
            start.Anchor=AnchorStyles.None;
            start.Height=40;
            now.Controls.Add(schedule,0,0);
            now.Controls.Add(queueNote,0,1);
            now.Controls.Add(start,1,0);
            now.SetRowSpan(start,2);
            grid.Controls.Add(now,0,1);
            heading.Dock=DockStyle.Fill;
            heading.Font=new Font("Segoe UI",12,FontStyle.Bold);
            heading.TextAlign=ContentAlignment.BottomLeft;
            grid.Controls.Add(heading,0,2);
            count.Dock=DockStyle.Fill;
            count.Font=new Font("Segoe UI",11,FontStyle.Bold);
            count.ForeColor=accent;
            grid.Controls.Add(count,0,3);
            detail.Dock=DockStyle.Fill;
            detail.AutoEllipsis=true;
            grid.Controls.Add(detail,0,4);
            list.View=View.Details;
            list.FullRowSelect=true;
            list.HeaderStyle=ColumnHeaderStyle.Nonclickable;
            list.Dock=DockStyle.Fill;
            list.BorderStyle=BorderStyle.FixedSingle;
            list.Columns.Add("Game",300);
            list.Columns.Add("Drive",72);
            list.Columns.Add("Current setting",159);
            list.Columns.Add("New setting",155);
            list.Resize+=delegate{
                list.Columns[0].Width=Math.Max(180,list.ClientSize.Width-list.Columns[1].Width-list.Columns[2].Width-list.Columns[3].Width-28);
            };
            var listPanel=new Panel{ Dock=DockStyle.Fill };
            listPanel.Controls.Add(list);
            listPanel.Controls.Add(empty);
            empty.BringToFront();
            grid.Controls.Add(listPanel,0,5);
            var opts=new FlowLayoutPanel { Dock=DockStyle.Fill,WrapContents=false };
            demos.Text="Include installed demos and betas";
            demos.AutoSize=true;
            demos.CheckedChanged+=delegate{ ScanNow(); };
            opts.Controls.Add(demos);
            ButtonStyle(issues,"Details",95);
            issues.Height=29;
            issues.Click+=delegate{ MessageBox.Show(this,String.Join("\r\n",plan.Warnings.Take(15)),"Skipped items"); };
            opts.Controls.Add(issues);
            grid.Controls.Add(opts,0,6);
            state.Dock=DockStyle.Fill;
            state.TextAlign=ContentAlignment.MiddleLeft;
            grid.Controls.Add(state,0,7);
            var bar=new FlowLayoutPanel { Dock=DockStyle.Fill,WrapContents=false,FlowDirection=FlowDirection.RightToLeft };
            ButtonStyle(apply,"Apply settings",211);
            apply.BackColor=accent;
            apply.ForeColor=Color.White;
            apply.FlatAppearance.BorderSize=0;
            apply.Font=new Font("Segoe UI",10,FontStyle.Bold);
            ButtonStyle(undo,"Restore backup...",170);
            ButtonStyle(scan,"Rescan",106);
            bar.Controls.AddRange(new Control[]{apply,undo,scan});
            grid.Controls.Add(bar,0,8);
            scan.Click+=delegate{ ScanNow(); };
            undo.Click+=delegate{ ChooseBackup(); };
            apply.Click+=delegate{ Commit(); };
            start.Click+=delegate{ StartScheduled(); };
            Shown+=delegate{ ScanNow(); };
            FormClosing+=delegate(object sender,FormClosingEventArgs args){ if(busy && args.CloseReason==CloseReason.UserClosing) args.Cancel=true; };
            timer.Tick+=delegate{
                if(busy) return;
                if(watch!=null && !watch.Done) {watch.Poll(); UpdatePanel();}
                if (SteamFiles.Running()!=wasRunning || (wasRunning && ++ticks>=25)) ScanNow();
            };
        }

        void ScanNow()
        {
            timer.Stop();
            ticks=0;
            UseWaitCursor=true;
            apply.Enabled=false;
            start.Enabled=false;
            schedule.Text="Scanning Steam...";
            queueNote.Text="";
            empty.Visible=false;
            list.Visible=false;
            plan=null;
            list.BeginUpdate();
            list.Items.Clear();
            issues.Visible=false;
            demos.Visible=restore==null;
            undo.Text=restore==null?"Restore backup...":"Back to setup";
            try
            {
                wasRunning=SteamFiles.Running();
                plan=SteamFiles.Scan(SteamFiles.Root(),demos.Checked,restore);
                int n=plan.Changes.Count;
                UpdatePanel();
                bool showQueue=!plan.Restore && n==0 && plan.Scheduled.Count>0;
                heading.Text=showQueue ? "Scheduled games" : plan.Restore ? "Restore preferences" : "Future updates";
                list.Columns[2].Text=showQueue ? "Scheduled for" : "Current setting";
                list.Columns[3].Text=showQueue ? "Download size" : "New setting";
                foreach(Entry e in showQueue ? plan.Scheduled : plan.Changes)
                {
                    string current=showQueue ? new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddSeconds(Int64.Parse(e.Delay)).ToLocalTime().ToString("g") : Entry.Label(e.Before);
                    string next=showQueue ? Volume(new List<Entry>{e}) : Entry.Label(e.After);
                    var row=new ListViewItem(new[]{e.Name+(e.Demo?"  (demo)":""),e.Drive,current,next});
                    if(list.Items.Count%2!=0) row.BackColor=Color.FromArgb(240,246,248);
                    list.Items.Add(row);
                }
                count.Text=plan.Restore ? "Restore preview   /   "+n+" to restore   /   "+plan.NotRestored+" skipped"
                    : showQueue ? "All "+plan.Installed+" eligible games already use immediate updates for future patches."
                    : plan.Installed+" installed   /   "+plan.Already+" already set to immediate   /   "+n+" to change";
                detail.Text=plan.Restore ? "Only games still set to immediate updates are eligible. Later game patches are preserved."
                    : plan.Libraries+" libraries scanned. Skipped "+plan.Excluded+" non-game items, "+plan.Incomplete+" incomplete "+(plan.Incomplete==1?"install":"installs")+" and "+plan.Demos+" demos.";
                if(plan.Warnings.Count>0) detail.Text+="  "+plan.Warnings.Count+" scan warnings.";
                issues.Visible=plan.Warnings.Count>0;
                empty.Text=plan.Restore ? "No saved preferences need restoring." :
                    (plan.Installed==0 ? "No eligible games found." : "All eligible games are set to immediately download future patches.")+
                    "\r\n\r\nRun this tool again after installing new games.";
                list.Visible=list.Items.Count>0;
                empty.Visible=list.Items.Count==0;
                apply.Text=n==0 ? (plan.Restore?"Nothing to restore":"Settings up to date") :
                    (plan.Restore?"Restore ":"Apply to ")+n+(n==1?" game":" games");
                apply.Enabled=n>0 && !wasRunning;
                state.ForeColor=wasRunning ? Color.FromArgb(141,74,12) : navy;
                state.Text=n==0 ? (plan.Restore ? "Restoring preferences does not cancel active downloads." : "Settings backups are saved in the Steam update backups folder beside this tool.") : wasRunning
                    ? "Steam is running. Let active downloads finish or pause them, then choose Steam > Exit. This preview refreshes when Steam closes."
                    : plan.Restore ? "Keep Steam closed while restoring your backup."
                    : "Keep Steam closed while applying “Immediately download updates”. A backup will be saved beside this tool.";
            }
            catch(Exception ex)
            {
                schedule.Text="Queue unavailable";
                start.Enabled=false;
                count.Text="Could not finish the scan";
                detail.Text="";
                state.Text=ex.Message;
                state.ForeColor=Color.Maroon;
            }
            finally { list.EndUpdate(); UseWaitCursor=false; if(!busy) timer.Start(); }
        }

        internal static string Volume(List<Entry> entries)
        {
            double bytes=entries.Sum(x=>(double)x.Remaining);
            if(bytes<=0) return "Size unknown";
            if(bytes>=1000000000) return (bytes/1000000000).ToString("0.##")+" GB";
            return bytes>=1000000 ? (bytes/1000000).ToString("0.#")+" MB" : Math.Ceiling(bytes/1000)+" KB";
        }

        void UpdatePanel()
        {
            if(busy || plan==null) return;
            if(plan.Restore)
            {
                schedule.Text="Restoring future update preferences";
                queueNote.Text="Choose Back to setup to manage scheduled game downloads.";
                start.Enabled=false;
                return;
            }
            int n=plan.Scheduled.Count;
            schedule.Text=n==0 ? "No scheduled updates waiting" :
                (n+(n==1?" scheduled update":" scheduled updates")+"   /   "+Volume(plan.Scheduled));
            start.Enabled=watch==null || watch.Done;
            queueNote.Text=n==0 ? "Paused downloads and games already in the queue are left alone." :
                (wasRunning ? "Steam will restart after confirmation. " : "Steam will open after confirmation. ")+"Future preferences stay the same.";
            if (watch!=null)
            {
                if(!watch.Done) queueNote.Text="Waiting for Steam to confirm the queue. "+watch.Confirmed+" of "+watch.Total+" confirmed.";
                else if(watch.Total==watch.Confirmed) queueNote.Text="Steam confirmed all "+watch.Total+" requested updates in the queue.";
                else queueNote.Text="Steam confirmed "+watch.Confirmed+" of "+watch.Total+" requests. Check Downloads for the remaining games.";
            }
        }

        async void StartScheduled()
        {
            if (busy || restore!=null) return;
            watch=null;
            ScanNow();
            if(plan==null || !start.Enabled) return;
            timer.Stop();
            if(plan.Scheduled.Count==0)
            {
                MessageBox.Show(this,"There are no scheduled game updates to move. Active, paused and already queued downloads are left alone.","No waiting updates",MessageBoxButtons.OK,MessageBoxIcon.Information);
                timer.Start();
                return;
            }
            var picked=plan.Scheduled;
            string root=null;
            bool closedByUs=false, launched=false, saved=false;
            try
            {
                root=SteamFiles.Root();
                bool restart=SteamFiles.Running();
                if(restart && SteamFiles.Playing()) throw new IOException("Save and close your running game before restarting Steam.");
                string names=String.Join("\r\n",picked.Take(10).Select(e=>"  "+e.Name));
                if(picked.Count>10) names+="\r\n  and "+(picked.Count-10)+" more";
                string prompt="Queue "+picked.Count+(picked.Count==1?" scheduled game update":" scheduled game updates")+" now?  ("+Volume(picked)+")\r\n\r\n"+names+
                    "\r\n\r\n"+(restart ? "This will ask Steam to exit normally and restart it. Close any running games first. Downloads may pause briefly."
                    : "This will open Steam to Downloads.")+
                    "\r\n\r\nOnly the saved download times and queue priorities will change. Future update settings will stay the same.";
                if(MessageBox.Show(this,prompt,restart?"Restart Steam and queue updates?":"Open Steam and queue updates?",
                    MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return;
                busy=true;
                start.Enabled=scan.Enabled=apply.Enabled=undo.Enabled=demos.Enabled=false;
                if(restart && SteamFiles.Running())
                {
                    schedule.Text="Waiting for Steam to exit";
                    queueNote.Text="Finish any Steam prompts. If Steam stays open, nothing will change.";
                    SteamFiles.Launch(root,true);
                    for(int i=0;i<120 && SteamFiles.Running();i++) await Task.Delay(500);
                    if(SteamFiles.Running()) throw new IOException("Steam is still running. Exit Steam manually and retry. No queue changes were made.");
                    closedByUs=true;
                    await Task.Delay(1000);
                }
                schedule.Text="Preparing scheduled updates";
                queueNote.Text="Rechecking the selected games before opening Steam.";
                var requested=SteamFiles.QueueNow(picked,backups);
                saved=requested.Count>0;
                if(saved) watch=new QueueWatch(root,requested);
                if(saved || closedByUs) {SteamFiles.Launch(root,false); launched=true;}
                if(!saved) MessageBox.Show(this,"None of the previewed updates are still scheduled. The queue was left unchanged.","Queue changed");
                else if(requested.Count<picked.Count) MessageBox.Show(this,"Requested "+requested.Count+" updates. Skipped "+(picked.Count-requested.Count)+" entries that changed since the preview.","Queue changed");
            }
            catch(Exception ex)
            {
                string extra="";
                if(closedByUs && !saved && !launched && !SteamFiles.Running())
                {
                    try {SteamFiles.Launch(root,false);}
                    catch {extra="\r\nPlease reopen Steam manually.";}
                }
                if(saved && !launched) extra="\r\nThe queue changes were saved. Open Steam manually and check Downloads.";
                MessageBox.Show(this,ex.Message+extra,"Steam update queue",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
            finally
            {
                busy=false;
                scan.Enabled=undo.Enabled=demos.Enabled=true;
                ScanNow();
            }
        }

        void ChooseBackup()
        {
            if(restore!=null){ restore=null; ScanNow(); return; }
            using(var dlg=new OpenFileDialog { Title="Select an earlier settings backup",Filter="Steam update backups|Steam-settings-*.txt",InitialDirectory=Directory.Exists(backups)?backups:AppDomain.CurrentDomain.BaseDirectory })
            {
                if(dlg.ShowDialog(this)!=DialogResult.OK) return;
                try { restore=SteamFiles.LoadBackup(dlg.FileName); ScanNow(); }
                catch(Exception ex){ MessageBox.Show(this,ex.Message,"Could not read backup"); }
            }
        }

        void Commit()
        {
            if(plan==null || !apply.Enabled) return;
            timer.Stop();
            string question=plan.Restore ? "Restore previous update preferences for the "+plan.Changes.Count+" games shown?"
                : "Set all "+plan.Changes.Count+" games shown to immediately download future patches?\r\n\r\nThis can increase bandwidth use. Previous preferences will be saved in the Steam update backups folder beside this tool.";
            if(MessageBox.Show(this,question,"Confirm settings",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)
            { timer.Start(); return; }
            try
            {
                UseWaitCursor=true;
                string file=SteamFiles.Apply(plan,backups);
                UseWaitCursor=false;
                string msg=(plan.Restore?"Restored":"Updated")+" and verified "+plan.Changes.Count+" preferences.\r\n\r\nReopen Steam to load the settings. Existing downloads may keep their scheduled times.";
                if(file!=null) msg+="\r\n\r\nBackup saved to\r\n"+file;
                MessageBox.Show(this,msg,"Settings saved",MessageBoxButtons.OK,MessageBoxIcon.Information);
                restore=null;
            }
            catch(Exception ex){ UseWaitCursor=false; MessageBox.Show(this,ex.Message,"Could not finish",MessageBoxButtons.OK,MessageBoxIcon.Warning); }
            finally { ScanNow(); }
        }

        [STAThread]
        public static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainWindow());
        }
    }
}
