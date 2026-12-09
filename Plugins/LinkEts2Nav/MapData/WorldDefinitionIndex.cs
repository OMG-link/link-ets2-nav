using System.Collections.ObjectModel;
using System.Globalization;
using TruckLib.Sii;

namespace LinkEts2Nav.Map;

public sealed record GameResourceDefinition(string Resource,Unit Unit,string Descriptor);

/// <summary>Shared structured projections of the model, sign, prefab and hookup catalogues.</summary>
public sealed class WorldDefinitionIndex
{
    public IReadOnlyDictionary<string,SpeedCameraParameters> Cameras {get;}
    public IReadOnlyDictionary<string,GameResourceDefinition> Models {get;}
    public IReadOnlyDictionary<string,GameResourceDefinition> Signs {get;}
    public IReadOnlyDictionary<string,GameResourceDefinition> Prefabs {get;}
    internal IReadOnlyDictionary<string, IReadOnlyList<string?>> SemaphoreProfiles { get; }
    internal SemaphoreProfileIndex SignalProfiles { get; }
    internal WorldDefinitionIndex(GameDataManager data)
    {
        var cameras=new Dictionary<string,SpeedCameraParameters>(StringComparer.Ordinal);
        var models=new Dictionary<string,GameResourceDefinition>(StringComparer.Ordinal);
        var signs=new Dictionary<string,GameResourceDefinition>(StringComparer.Ordinal);
        var prefabs=new Dictionary<string,GameResourceDefinition>(StringComparer.Ordinal);
        var profiles = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.Ordinal);
        var signalProfiles = new Dictionary<string, (Unit, string)>(StringComparer.Ordinal);
        var signalModels = new Dictionary<string, (Unit, string)>(StringComparer.Ordinal);
        foreach(string path in data.GetFiles("/unit/hookup/").Where(p=>p.EndsWith(".sii",StringComparison.OrdinalIgnoreCase)))
            data.TryDefinitions(path,document=>
            {
                foreach(var unit in document.OfClass("speed_camera"))
                {
                    unit.Attributes.TryGetValue("measurement_distance",out var distance);
                    unit.Attributes.TryGetValue("reverse_direction",out var reverse);
                    unit.Attributes.TryGetValue("trigger_distance",out var radius);
                    var (measurement, reversed) = CameraValues((object?)distance, (object?)reverse);
                    float trigger = Convert.ToSingle((object?)radius, CultureInfo.InvariantCulture);
                    if (!float.IsFinite(trigger) || trigger < 0)
                        throw new InvalidDataException($"Invalid trigger distance for speed camera {unit.Name}.");
                    cameras[unit.Name] = new(measurement, trigger, reversed);
                }
            });
        foreach(string path in data.GetFiles("/def/world/").Where(p=>p.EndsWith(".sii",StringComparison.OrdinalIgnoreCase)&&
            new[]{"model.","sign.","prefab.","semaphore_profile.","semaphore_model."}.Any(prefix=>Path.GetFileName(p).StartsWith(prefix,StringComparison.Ordinal))))
            data.TryDefinitions(path,document=>
            {
                foreach(var unit in document.OfClass("prefab_model"))
                    if(unit.Attributes.ContainsKey("prefab_desc"))prefabs[unit.Name.Split('.').Last()]=new(path,unit,Text(unit,"prefab_desc"));
                foreach(var unit in document.OfClass("model_def"))
                    if(unit.Attributes.ContainsKey("model_desc"))models[unit.Name.Split('.').Last()]=new(path,unit,Text(unit,"model_desc"));
                foreach(var unit in document.OfClass("sign_model"))
                    if(unit.Attributes.ContainsKey("model_desc"))signs[unit.Name.Split('.').Last()]=new(path,unit,Text(unit,"model_desc"));
                foreach (var unit in document.OfClass("tr_semaphore_profile"))
                {
                    profiles[unit.Name.Split('.').Last()] = TollGateMap.ReadTypes(unit);
                    signalProfiles[unit.Name] = (unit, path);
                }
                foreach (var unit in document.OfClass("tr_semaphore_model"))
                    signalModels[unit.Name] = (unit, path);
            });
        Cameras=new ReadOnlyDictionary<string,SpeedCameraParameters>(cameras);
        Models=new ReadOnlyDictionary<string,GameResourceDefinition>(models);
        Signs=new ReadOnlyDictionary<string,GameResourceDefinition>(signs);
        Prefabs=new ReadOnlyDictionary<string,GameResourceDefinition>(prefabs);
        SemaphoreProfiles = new ReadOnlyDictionary<string, IReadOnlyList<string?>>(profiles);
        SignalProfiles = new(signalProfiles, signalModels);
    }
    public static (float MeasurementDistance,bool ReverseDirection) CameraValues(object? distance,object? reverse)
    {
        float value=Convert.ToSingle(distance,CultureInfo.InvariantCulture);
        bool reversed=Convert.ToBoolean(reverse,CultureInfo.InvariantCulture);
        if(!float.IsFinite(value)||value<0)throw new InvalidDataException("Speed-camera measurement distance must be finite and nonnegative.");
        return(value,reversed);
    }
    internal static string Text(Unit unit,string key)
    {
        if(!unit.Attributes.TryGetValue(key,out var value)||value is null)return "";
        object boxed=value;
        return (Convert.ToString(boxed.GetType().GetProperty("Value")?.GetValue(boxed)??boxed,CultureInfo.InvariantCulture)??"").Trim('"');
    }
}
