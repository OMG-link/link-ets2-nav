using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using TruckLib.ScsMap;
using ScsModel = TruckLib.ScsMap.Model;

namespace LinkEts2Nav.Map;

internal static class CameraSource
{
    internal static bool IsSource(MapItem item) => item is Sign or ScsModel { ModelHookups: true };

    internal static bool HasLocators(GameDataManager data, ScsModel model)
        => data.World.Models.GetValueOrDefault(model.Name.ToString())?.Descriptor is { } descriptor &&
            data.GetModelLocators(descriptor).Count > 0;

    internal static IEnumerable<CameraObservation> Read(GameDataManager data, SingleNodeItem item, Node node,
        List<string>? diagnostics = null)
    {
        string? descriptor = null;
        Vector3 scale = Vector3.One;
        string variant = "default";
        if (item is ScsModel modelItem)
        {
            descriptor=data.World.Models.GetValueOrDefault(modelItem.Name.ToString())?.Descriptor;
            scale = modelItem.Scale;
            variant = modelItem.Variant.ToString();
        }
        else if (item is Sign signItem)
        {
            descriptor=data.World.Signs.GetValueOrDefault(signItem.Model.ToString())?.Descriptor;
            variant = signItem.Variant.ToString();
            if (signItem.FollowRoadDir)
            {
                diagnostics?.Add($"Sign {item.Uid:x}: runtime FollowRoadDir placement cannot be reproduced yet.");
                yield break;
            }
        }
        if (descriptor == null) yield break;
        if (string.IsNullOrEmpty(variant)) variant = "default";
        var locators = data.GetModelLocators(descriptor);
        if (locators.Count == 0) yield break;
        var active = data.GetModelVariant(descriptor, variant);
        foreach (var locator in locators)
        {
            if (!active.Visible.Contains(locator.PartIndex)) continue;
            Vector3 worldPosition = node.Position + Vector3.Transform(locator.Position * scale, node.Rotation);
            var worldRotation = Quaternion.Normalize(node.Rotation * locator.Rotation);
            Vector3 optical = Vector3.Transform(-Vector3.UnitZ, worldRotation);
            Vector3 direction = locator.ReverseDirection ? optical : -optical;
            yield return new CameraObservation($"{item.Uid:x}:{locator.Name}", worldPosition,
                worldPosition + optical * locator.MeasurementDistance, direction,
                locator.TriggerDistance > 0, descriptor, locator.Hookup)
            {
                LocatorName = locator.Name,
                ModelVariant = variant,
                ActivePartVerified = true,
                MetadataFingerprint = Fingerprint(descriptor, variant, locator, active.Fingerprint),
                LocalToWorld = Matrix4x4.CreateScale(locator.Scale) * Matrix4x4.CreateFromQuaternion(locator.Rotation) * Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(node.Rotation),
                MeasurementDistanceMeters = locator.MeasurementDistance,
                TriggerDistanceMeters = locator.TriggerDistance,
                ReverseDirection = locator.ReverseDirection,
                LocatorRotation = worldRotation
            };
        }
    }

    private static string Fingerprint(string descriptor, string variant, SpeedCameraLocator locator, string pmdHash)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(descriptor); writer.Write(variant); writer.Write(locator.Name); writer.Write(locator.Hookup);
            writer.Write(locator.Position.X); writer.Write(locator.Position.Y); writer.Write(locator.Position.Z);
            writer.Write(locator.Rotation.X); writer.Write(locator.Rotation.Y); writer.Write(locator.Rotation.Z); writer.Write(locator.Rotation.W);
            writer.Write(locator.PartIndex); writer.Write(locator.Scale); writer.Write(locator.MeasurementDistance); writer.Write(locator.ReverseDirection);
            writer.Write(pmdHash);
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));
    }

}
