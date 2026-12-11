using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Xml.Linq;
using LinkEts2Nav.Map;

namespace LinkEts2Nav.Probe;

internal static class BorderStationAudit
{
    public static int Run(string[] args)
    {
        if(args.Contains("--help")||args.Length<2)
        {
            Console.WriteLine("用法：audit-border-stations <ETS2 安装目录> <输出目录> [--game-log 文件] [--reference 编号图索引.json]");
            return args.Contains("--help")?0:2;
        }
        try { return Scan(args); }
        catch(Exception error)
        {
            Console.Error.WriteLine($"边检站离线检查失败。{error}");
            return 1;
        }
    }

    private static int Scan(string[] args)
    {
        string? gameLog=null,reference=null;
        for(int i=2;i<args.Length;i+=2)
        {
            if(i+1>=args.Length)throw new ArgumentException($"Missing value after {args[i]}.");
            switch(args[i])
            {
                case "--game-log" when gameLog is null:gameLog=args[i+1];break;
                case "--reference" when reference is null:reference=args[i+1];break;
                default:throw new ArgumentException($"Unexpected option {args[i]}.");
            }
        }
        string root=Path.GetFullPath(args[0]);
        var version=FileVersionInfo.GetVersionInfo(Path.Combine(root,"bin","win_x64","eurotrucks2.exe"));
        var archives=gameLog is null?OfficialArchiveMount.FindInstalledArchives(root):TrafficSignalAudit.MountedArchives(root,gameLog,version);
        using var mount=new OfficialArchiveMount(archives);
        using var data=new GameDataManager(mount.FileSystem);
        var inventory=data.ScanBorderStations(CancellationToken.None);
        var cards=reference is null?[]:ReadCards(reference,version.FileVersion);
        var expected=cards.SelectMany(card=>card.Inside).ToHashSet();
        var differences=cards.Select(card=>new
        {
            card.Number,card.Title,Expected=card.Inside.Length,
            Confirmed=card.Inside.Count(uid=>inventory.ThroughTraffic.Contains(uid)),
            Missing=card.Inside.Where(uid=>inventory.ThroughTraffic.Contains(uid)&&!inventory.Inside.Contains(uid)).Select(Hex).ToArray(),
            WithoutContinuousTruckPassage=card.Inside.Where(uid=>!inventory.ThroughTraffic.Contains(uid)).Select(Hex).ToArray()
        }).ToArray();
        var extra=cards.Length==0?[]:inventory.Inside.Where(uid=>!expected.Contains(uid)&&inventory.ThroughTraffic.Contains(uid)).Order().Select(Hex).ToArray();
        var hardInside=BorderStationIndex.ManualBoundaries.Where(inventory.Inside.Contains).Select(Hex).ToArray();
        string output=Path.GetFullPath(args[1]);
        Directory.CreateDirectory(output);
        var panels=Panels(inventory,cards);
        var report=new
        {
            GameVersion=version.FileVersion,Archives=archives.Select(Path.GetFileName),
            Inside=inventory.Inside.Order().Select(Hex),ReferenceAreas=cards.Length,ReferenceComponents=expected.Count,
            HardBoundaries=BorderStationIndex.ManualBoundaries.Order().Select(Hex),HardBoundariesInside=hardInside,
            Sources=inventory.Sources.Select(s=>new{s.Kind,Uid=Hex(s.Uid),s.Hookup,Position=new[]{s.Position.X,s.Position.Y,s.Position.Z},Component=s.Component is {} uid?Hex(uid):null}),
            Boundaries=inventory.Boundaries.Select(b=>new{Component=Hex(b.Component),From=b.From is {} from?Hex(from):null,Node=b.Node is {} node?Hex(node):null,b.Reason}),
            Areas=panels.Select(panel=>new{panel.Number,panel.Title,Components=panel.Geometry.Keys.Order().Select(Hex)}),
            Differences=differences,ExtraWithContinuousTruckPassage=extra
        };
        File.WriteAllText(Path.Combine(output,"border-stations.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
        WriteSvg(Path.Combine(output,"border-stations.svg"),panels,inventory.Sources);
        Console.WriteLine($"识别源 {inventory.Sources.Count}，站内组件 {inventory.Inside.Count}，人工边界误纳入 {hardInside.Length}，有连续卡车通路的差异 {extra.Length+differences.Sum(d=>d.Missing.Length)}。");
        return hardInside.Length==0&&extra.Length==0&&differences.All(diff=>diff.Missing.Length==0)?0:1;
    }

    private sealed record Card(int Number,string Title,ulong[] Inside);
    private sealed record Panel(int Number,string Title,Dictionary<ulong,Vector3[][]> Geometry);

    private static Card[] ReadCards(string path,string? version)
    {
        using var input=JsonDocument.Parse(File.ReadAllText(path));
        if(input.RootElement.GetProperty("version").GetString()!=version)
            throw new InvalidDataException("Border station reference and installed game versions differ.");
        return input.RootElement.GetProperty("cards").EnumerateArray().Select(card=>new Card(
            card.GetProperty("number").GetInt32(),card.GetProperty("title").GetString()!,
            card.GetProperty("inside").EnumerateArray().Select(uid=>ulong.Parse(uid.GetString()!,NumberStyles.HexNumber,CultureInfo.InvariantCulture)).ToArray())).ToArray();
    }

    private static Panel[] Panels(BorderStationInventory inventory,Card[] cards)
    {
        var geometry=inventory.Areas.SelectMany(area=>area.Geometry).ToDictionary();
        var panels=cards.Select(card=>new Panel(card.Number,card.Title,card.Inside.Where(geometry.ContainsKey)
            .ToDictionary(uid=>uid,uid=>geometry[uid]))).ToList();
        var assigned=panels.SelectMany(panel=>panel.Geometry.Keys).ToHashSet();
        foreach(var area in inventory.Areas)
        {
            var unassigned=area.Geometry.Where(pair=>!assigned.Contains(pair.Key)).ToArray();
            if(unassigned.Length==0)continue;
            var matching=panels.Take(cards.Length).MaxBy(panel=>panel.Geometry.Keys.Count(area.Geometry.ContainsKey));
            if(matching is not null&&matching.Geometry.Keys.Any(area.Geometry.ContainsKey))
                foreach(var (uid,lines) in unassigned)matching.Geometry.Add(uid,lines);
            else panels.Add(new(panels.Count+1,Hex(unassigned[0].Key),unassigned.ToDictionary()));
        }
        return panels.ToArray();
    }

    private static void WriteSvg(string file,Panel[] panels,IReadOnlyList<BorderSource> sources)
    {
        XNamespace svg="http://www.w3.org/2000/svg";
        var canvas=new XElement(svg+"svg",new XAttribute("viewBox",$"0 0 1200 {Math.Max(1,(panels.Length+2)/3)*210}"),
            new XElement(svg+"style","text{font:14px sans-serif} polyline{fill:none;stroke:#216451;stroke-width:1.4} circle{fill:#df9133}"));
        for(int i=0;i<panels.Length;i++)
        {
            var panel=panels[i];
            var group=new XElement(svg+"g",new XAttribute("transform",$"translate({i%3*400},{i/3*210})"));
            group.Add(new XElement(svg+"text",new XAttribute("x",12),new XAttribute("y",19),$"{panel.Number:D2} {panel.Title}"));
            var lines=panel.Geometry.Values.SelectMany(lines=>lines).Where(line=>line.Length>0).ToArray();
            var points=lines.SelectMany(line=>line).ToArray();
            if(points.Length>0)
            {
                float minX=points.Min(p=>p.X),minZ=points.Min(p=>p.Z);
                float scale=Math.Min(365/Math.Max(1,points.Max(p=>p.X)-minX),168/Math.Max(1,points.Max(p=>p.Z)-minZ));
                foreach(var line in lines)group.Add(new XElement(svg+"polyline",new XAttribute("points",string.Join(" ",
                    line.Select(p=>FormattableString.Invariant($"{12+(p.X-minX)*scale:F1},{30+(p.Z-minZ)*scale:F1}"))))));
                foreach(var source in sources.Where(source=>source.Component is {} uid&&panel.Geometry.ContainsKey(uid)))
                    group.Add(new XElement(svg+"circle",new XAttribute("r",2),
                        new XAttribute("cx",12+(source.Position.X-minX)*scale),new XAttribute("cy",30+(source.Position.Z-minZ)*scale)));
            }
            canvas.Add(group);
        }
        new XDocument(canvas).Save(file);
    }

    private static string Hex(ulong uid)=>uid.ToString("X16",CultureInfo.InvariantCulture);
}
