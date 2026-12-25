using System.Reflection;
using System.Reflection.Emit;
using LinkEts2Nav;
using LinkEts2Nav.Replay;
using Gdm = LinkEts2Nav.Map.GameDataManager;

namespace Main.Tests;

public sealed class RerecordEntryTests
{
    [Fact]
    public void ApplicationLaunchesTheSameCommandWithTheStandaloneHost()
    {
        // The child process supplies its own host. The desktop entry must forward the
        // original command line and return the same status without dispatching separately.
        var body = Read(typeof(Program).Assembly.EntryPoint!).Where(op => op.Code != OpCodes.Nop);
        Assert.Collection(body,
            op => Assert.Equal(OpCodes.Ldarg_0, op.Code),
            op => Assert.Equal(Method(typeof(DriverHost), "get_Standalone"), op.Method),
            op => Assert.Equal(Method(typeof(Program), nameof(Program.RunCommand)), op.Method),
            op => Assert.Equal(OpCodes.Ret, op.Code));
    }

    [Fact]
    public void FormalDriversUseTheSameMethodsAndSynchronizeTheirGdm()
    {
        var launch = typeof(NavigationDriver);
        var navigation = typeof(NavigationSession);
        var run = Method(launch, nameof(NavigationDriver.Run));
        var rerecordCommand = Method(launch, nameof(NavigationDriver.Rerecord));
        var live = Method(launch, "StartLive");
        var rerecord = Method(typeof(RerecordSession), "Start");
        var compose = Method(launch, "StartRecordingGameLoop");
        var start = Method(navigation, "StartGameLoop");
        var startLoop = Method(navigation, "StartMainLoop", parameterCount: 2);
        var runLoop = Method(navigation, "RunFrames");
        var execute = Method(navigation, "ExecuteFrame");
        var dispatch = Method(navigation, "RunGameFrame");
        var gdmStart = Method(typeof(Gdm), nameof(Gdm.Start));

        CallsOnce(ThroughDelegates(run), live);
        CallsOnce(ThroughDelegates(rerecordCommand), rerecord);
        foreach (var entry in new[] { live, rerecord })
        {
            var body = Read(entry);
            CallsOnce(body, compose);
            CallsOnce(body, gdmStart);
            Assert.DoesNotContain(body, op => Equals(op.Method, dispatch) || Equals(op.Method, start));
        }

        var composition = Read(compose);
        CallsOnce(composition, start);
        var sync = Assert.Single(composition, op => op.Code == OpCodes.Ldftn &&
            Equals(op.Method, Method(typeof(Gdm), nameof(Gdm.SynchronizeFrame))));
        Assert.Equal(OpCodes.Ldarg_3, composition[Array.IndexOf(composition, sync) - 1].Code);

        var scheduling = ThroughDelegates(start);
        CallsOnce(scheduling, startLoop);
        CallsOnce(scheduling, dispatch);
        CallsOnce(ThroughDelegates(startLoop), runLoop);
        CallsOnce(Read(runLoop), execute);
        CallsOnce(Read(execute), Method(typeof(SessionRecording), "FinishFrame"));
    }

    [Fact]
    public void FormalRerecordCallsFullSessionWithTheSpecifiedPathAndOneBillionBytes()
    {
        var start = Read(Method(typeof(RerecordSession), "Start"));
        var call = Assert.Single(start, op => op.Code == OpCodes.Call &&
            Equals(op.Method, Method(typeof(ReplayRecorder), nameof(ReplayRecorder.StartFullSession))));
        var at = Array.IndexOf(start, call);
        var createDirectory = Array.FindLastIndex(start, at - 1,
            op => Equals(op.Method, typeof(Directory).GetMethod(nameof(Directory.CreateDirectory), [typeof(string)])));
        Assert.True(createDirectory >= 0);
        var arguments = start[(createDirectory + 1)..at].Where(op => op.Code != OpCodes.Nop).ToArray();
        var path = Assert.Single(arguments, op => Equals(op.Method, Method(typeof(RerecordSession), "get_OutputPath")));
        var budget = arguments[Array.IndexOf(arguments, path) + 1];
        Assert.True(budget.Code == OpCodes.Ldc_I4 || budget.Code == OpCodes.Ldc_I8);
        Assert.Equal(1_000_000_000L, budget.Number);
        Assert.DoesNotContain(start, op => Equals(op.Method, Method(typeof(ReplayRecorder), nameof(ReplayRecorder.StartRolling))));
    }

    [Fact]
    public void ProductionMethodsHaveOnlyRuntimeInputs()
    {
        Assert.Equal(3, Method(typeof(RerecordSession), "Start").GetParameters().Length);
        Assert.Equal(2, Method(typeof(NavigationSession), "Run").GetParameters().Length);
        Assert.DoesNotContain(typeof(NavigationSession).GetMethods(All),
            method => method.Name is "ConfigureFrameInterval" or "BeforeGameFrame" or "BeforeRestart");
    }

    private const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static MethodInfo Method(Type type, string name, int? parameterCount = null) =>
        Assert.Single(type.GetMethods(All), method => method.Name == name &&
            (parameterCount is null || method.GetParameters().Length == parameterCount));

    private static void CallsOnce(IEnumerable<Instruction> body, MethodInfo target) =>
        Assert.Single(body, op => (op.Code == OpCodes.Call || op.Code == OpCodes.Callvirt) && Equals(op.Method, target));

    private static IEnumerable<Instruction> ThroughDelegates(MethodInfo start)
    {
        var pending = new Stack<MethodInfo>();
        var seen = new HashSet<MethodInfo>();
        pending.Push(start);
        while (pending.TryPop(out var method))
        {
            if (!seen.Add(method)) continue;
            foreach (var op in Read(method))
            {
                yield return op;
                if (op.Code == OpCodes.Ldftn && op.Method is MethodInfo target && target.Module == start.Module)
                    pending.Push(target);
            }
        }
    }

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!).ToDictionary(code => code.Value);

    private static Instruction[] Read(MethodInfo method)
    {
        using var reader = new BinaryReader(new MemoryStream(method.GetMethodBody()!.GetILAsByteArray()!));
        var result = new List<Instruction>();
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            var first = reader.ReadByte();
            var code = Codes[first == 0xfe ? unchecked((short)(0xfe00 | reader.ReadByte())) : first];
            MethodBase? target = null;
            long? number = null;
            switch (code.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: reader.ReadByte(); break;
                case OperandType.InlineVar: reader.ReadInt16(); break;
                case OperandType.InlineMethod: target = method.Module.ResolveMethod(reader.ReadInt32()); break;
                case OperandType.InlineI: number = reader.ReadInt32(); break;
                case OperandType.InlineI8: number = reader.ReadInt64(); break;
                case OperandType.InlineSwitch:
                    var count = reader.ReadInt32();
                    reader.BaseStream.Position += 4L * count;
                    break;
                case OperandType.InlineR: reader.ReadDouble(); break;
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR: reader.ReadInt32(); break;
                default: throw new InvalidDataException($"Unsupported operand: {code.OperandType}");
            }
            result.Add(new Instruction(code, target, number));
        }
        return result.ToArray();
    }

    private sealed record Instruction(OpCode Code, MethodBase? Method, long? Number);
}
