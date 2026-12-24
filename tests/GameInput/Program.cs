using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using LinkEts2Nav.Input;
using LinkEts2Nav.Tests;

try
{
    string? samples = args switch
    {
        ["--samples", var directory] => directory,
        ["--managed-only"] => null,
        _ => throw new ArgumentException("Specify --samples <directory> or --managed-only.")
    };

    GameLogAcceptance.Run();
    GameLoopAcceptance.Run();
    GameReplayAcceptance.Run(samples);
    FrameAndLists();
    foreach (var afterCopy in new[] { false, true })
        foreach (var eventFirst in new[] { false, true })
            SynchronizationBoundary(afterCopy, eventFirst);
    SubscriptionsAndRetention();
    DisconnectAndRebuild();
    AvailabilityAndIndices();
    Events();
    Pressure();
    StopWhileConnecting();
    StopWhileReading();
    StopWhileEnqueueWaits();
    InputSourceAcceptance.Run();
    if (samples is null)
    {
        Console.WriteLine("Native v3 samples: Skipped (ManagedOnly).");
        Console.WriteLine("Managed game input checks passed.");
    }
    else
    {
        NativeSamples.VerifyCapacity(samples);
        Events(NativeSamples.Read(samples, "v3-events-and-availability").Take(9));
        Console.WriteLine("Verified both native v3 samples through frame queries and subscriptions.");
        Console.WriteLine("Game input acceptance passed.");
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

static void FrameAndLists()
{
    using var pipe = new GamePipeSession();
    var session = pipe.Session;
    pipe.Connect();
    pipe.Enqueue(GameSample.Full());
    session.SynchronizeFrame();
    var old = Check.Present(session.Frame);
    var oldRoute = Check.Present(old.Route.Value);
    using var deferredRoute = oldRoute.GetEnumerator();
    var lightList = Check.Present(old.Lights.Value);
    var groups = Check.Present(old.LightGroups.Value);
    using var deferredGroups = groups.GetEnumerator();

    Check.Equal(true, old.Telemetry.Paused);
    Check.Sequence(new[] { 1ul, 1ul, 2ul, 2ul }, oldRoute.Select(node => node.Uid));
    Check.Equal(12.5f, old.Telemetry.TruckNavigationDistance.Value);
    Check.Equal(400f, oldRoute[0].RemainingMeters);
    Check.Equal(48f, oldRoute[0].RemainingSeconds);
    Check.Sequence(new[] { new GameLightId(101, 1), new GameLightId(102, 1) }, groups.Select(group => group.Id));
    Check.Sequence(new[] { lightList[0], lightList[2] }, groups[0].Lights);
    Check.Sequence(new[] { lightList[1] }, groups[1].Lights);
    Check.Same(groups[0].Lights, old.GetLights(groups[0].Id).Value);
    Check.Same(groups[1].Lights, old.GetLights(groups[1].Id).Value);
    Check.Equal(0, Check.Present(old.GetLights(new(999, 1)).Value).Count);
    Check.Equal<GameLightId?>(null, lightList[3].Identity);
    Check.Sequence(new[] { 0f, 1f, 2f, 3f }, lightList.Select(light => light.X));

    pipe.Enqueue(GameSample.ChangeSpeed(15));
    pipe.Enqueue(GameSample.ChangeVehicles("Replacement", null));
    pipe.Enqueue(GameSample.ChangeLists());
    Check.Same(old, session.Frame);
    Check.Equal(10f, old.Telemetry.Speed.Value);
    Check.Equal("Truck", ConfigName(old.Truck));
    Check.Equal("First", ConfigName(old.Trailer(0)));
    session.SynchronizeFrame();

    var next = Check.Present(session.Frame);
    Check.Equal(15f, next.Telemetry.Speed.Value);
    Check.Equal("Replacement", ConfigName(next.Truck));
    Check.Equal(new Reported<GameConfiguration?>(true, null), next.Trailer(0));
    Check.Sequence(oldRoute.Skip(1), Check.Present(next.Route.Value));
    var nextGroup = Check.Present(next.GetLights(groups[0].Id).Value);
    Check.Equal(lightList[0], nextGroup[0]);
    Check.Equal(8u, nextGroup[1].State);
    Check.Equal(6.25f, nextGroup[1].TimeRemaining);
    Check.Equal(lightList[2] with { State = 8, TimeRemaining = 6.25f }, Check.Present(next.Lights.Value)[2]);
    Check.Equal(lightList[3], Check.Present(next.Lights.Value)[3]);
    Check.Equal(10f, old.Telemetry.Speed.Value);
    Check.Sequence(oldRoute, Drain(deferredRoute));
    Check.Sequence(groups, Drain(deferredGroups));
    Check.Equal(2u, groups[0].Lights[1].State);
    Check.Equal(2.25f, groups[0].Lights[1].TimeRemaining);
    Check.Reject<NotSupportedException>(() => ((IList<GameRouteNode>)oldRoute)[0] = default);
    Check.Reject<NotSupportedException>(() => ((IList<GameLight>)lightList)[0] = default);
    Check.Reject<NotSupportedException>(() => ((IList<GameLightGroup>)groups).Clear());
    Check.Reject<NotSupportedException>(() => ((IList<GameLight>)groups[0].Lights)[0] = default);
    Check.Reject<NotSupportedException>(() =>
        ((IDictionary<GameChannelKey, object?>)Check.Present(old.Telemetry.Channels)).Clear());
    Check.Reject<NotSupportedException>(() =>
        ((IDictionary<GameAttributeKey, object>)Check.Present(old.Truck.Value).Attributes).Clear());
}

static void SynchronizationBoundary(bool afterCopy, bool eventFirst)
{
    using var pipe = new GamePipeSession();
    var session = pipe.Session;
    using var fineReceipt = session.Fines.Subscribe();
    using var ferryReceipt = session.Ferries.Subscribe();
    pipe.Connect();
    pipe.Enqueue(GameSample.Full());
    pipe.Enqueue(GameSample.Event(0x20));
    var previous = session.FrameSnapshot;
    Check.Equal<GameState?>(null, pipe.DynamicState);
    using var locked = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var update = GameSample.ChangeSpeed(15);
    var ferry = GameSample.Event(0x22, eventFirst ? 10 : 15);
    Action hold = () =>
    {
        locked.Set();
        Check.Wait(release);
    };
    if (afterCopy)
        ReceiverObservations.Publishing = hold;
    else
        ReceiverObservations.Copying = hold;
    var frameTask = Task.Run(session.SynchronizeFrame);
    try
    {
        Check.Wait(locked);
        Check.Wait(Task.Run(() => VerifyPublishedFrame(session, previous, available: false)));
        pipe.Enqueue(eventFirst ? ferry : update);
        pipe.Enqueue(eventFirst ? update : ferry);
        Check.Equal(10f, pipe.DynamicState!.Telemetry.Speed.Value);
    }
    finally
    {
        release.Set();
        Check.Wait(frameTask);
        ReceiverObservations.Copying = null;
        ReceiverObservations.Publishing = null;
    }

    Check.Distinct(previous, session.FrameSnapshot);
    Check.Equal(true, session.GetGameAvailability());
    Check.Equal(false, previous.IsGameAvailable);
    Check.Equal<GameInputFrame?>(null, previous.Frame);
    Check.Equal(10f, Check.Present(session.Frame).Telemetry.Speed.Value);
    Check.Equal(10f, session.Fines.ReadNew(fineReceipt).Single().Telemetry.Speed.Value);
    Check.Equal(0, session.Ferries.ReadNew(ferryReceipt).Count);
    session.SynchronizeFrame();
    Check.Equal(15f, Check.Present(session.Frame).Telemetry.Speed.Value);
    Check.Equal(eventFirst ? 10f : 15f, session.Ferries.ReadNew(ferryReceipt).Single().Telemetry.Speed.Value);
    Check.Equal(0, session.Fines.ReadNew(fineReceipt).Count);
}

static void SubscriptionsAndRetention()
{
    using var pipe = new GamePipeSession();
    var session = pipe.Session;
    pipe.Connect();
    pipe.Enqueue(GameSample.Full());
    using var a = session.Fines.Subscribe();
    var fine = GameSample.Event(0x20);
    pipe.Enqueue(fine);
    pipe.Enqueue(fine);
    using var b = session.Fines.Subscribe();
    session.SynchronizeFrame();
    using var c = session.Fines.Subscribe();
    var first = session.Fines.ReadNew(a);
    Check.Equal(2, first.Count);
    Check.Sequence(first, session.Fines.ReadNew(b), (left, right) => ReferenceEquals(left, right));
    Check.Equal(first[0].Amount, first[1].Amount);
    Check.Equal(first[0].Offence, first[1].Offence);
    Check.Equal(0, session.Fines.ReadNew(c).Count);
    Check.Equal(0, session.Fines.ReadNew(a).Count);
    Check.Equal(0, session.Fines.ReadNew(b).Count);
    c.Dispose();
    Check.Reject<ObjectDisposedException>(() => session.Fines.ReadNew(c));

    using var toll = session.Tolls.Subscribe();
    pipe.Enqueue(GameSample.Event(0x21));
    for (ulong i = 1; i <= 2048; i++)
        pipe.Enqueue(GameSample.Event(0x20, time: i));
    session.SynchronizeFrame();
    Check.Sequence(Enumerable.Range(1025, 1024).Select(i => (ulong)i),
        session.Fines.ReadNew(a).Select(item => item.SimulationTime));

    using var ferry = session.Ferries.Subscribe();
    for (ulong i = 1; i <= 2048; i++)
    {
        pipe.Enqueue(GameSample.Event(0x22, time: i));
        if (i % 1024 == 0)
            session.SynchronizeFrame();
    }
    Check.Sequence(Enumerable.Range(1025, 1024).Select(i => (ulong)i),
        session.Ferries.ReadNew(ferry).Select(item => item.SimulationTime));
    Check.Equal(1, session.Tolls.ReadNew(toll).Count);
}

static void DisconnectAndRebuild()
{
    GameInputSession previous;
    GameInputSession.EventStream<GameFine>.Subscription oldReceipt;
    using (var pipe = new GamePipeSession())
    {
        previous = pipe.Session;
        oldReceipt = previous.Fines.Subscribe();
        previous.SynchronizeFrame();
        Check.Equal<GameInputFrame?>(null, previous.Frame);
        pipe.Connect();
        previous.SynchronizeFrame();
        Check.Equal<GameInputFrame?>(null, previous.Frame);
        var waiting = previous.FrameSnapshot;
        pipe.Enqueue(GameSample.Full());
        Check.Wait(Task.Run(() => VerifyPublishedFrame(previous, waiting, available: false)));
        previous.SynchronizeFrame();
        var published = previous.FrameSnapshot;
        var oldFrame = Check.Present(previous.Frame);
        pipe.Enqueue(GameSample.Event(0x20));

        using var disconnected = new ManualResetEventSlim();
        ReceiverObservations.Disconnected = disconnected.Set;
        pipe.ClosePipe();
        Check.Wait(disconnected);
        Check.Wait(Task.Run(() => VerifyPublishedFrame(previous, published, available: true)));
        previous.SynchronizeFrame();
        Check.Equal<GameInputFrame?>(null, previous.Frame);
        Check.Equal(false, previous.GetGameAvailability());
        Check.Equal(new GameConnection(true, false), previous.FrameSnapshot.Connection);
        Check.Equal(new GameConnection(true, true), published.Connection);
        Check.Equal(true, published.IsGameAvailable);
        Check.Same(oldFrame, published.Frame);
        var fine = previous.Fines.ReadNew(oldReceipt).Single();
        Check.Equal(10f, fine.Telemetry.Speed.Value);

        pipe.Connect();
        previous.SynchronizeFrame();
        Check.Equal<GameInputFrame?>(null, previous.Frame);
        Check.Equal(false, previous.GetGameAvailability());
        pipe.Enqueue(GameSample.NewConnection());
        pipe.Enqueue(GameSample.Event(0x20, speed: 60, time: 201));
        previous.SynchronizeFrame();
        var newFrame = Check.Present(previous.Frame);
        Check.Equal(60f, newFrame.Telemetry.Speed.Value);
        Check.Equal(false, newFrame.Job.Known);
        Check.Equal(false, newFrame.Route.Known);
        Check.Equal(false, newFrame.LightGroups.Known);
        Check.Equal(60f, previous.Fines.ReadNew(oldReceipt).Single().Telemetry.Speed.Value);
        Check.Equal(10f, oldFrame.Telemetry.Speed.Value);
        Check.Equal(10f, fine.Telemetry.Speed.Value);
    }

    using (oldReceipt)
    using (var pipe = new GamePipeSession())
    {
        Check.Equal<GameInputFrame?>(null, previous.Frame);
        Check.Equal(false, previous.GetGameAvailability());
        Check.Reject<ObjectDisposedException>(() => previous.Fines.ReadNew(oldReceipt));
        Check.Reject<ArgumentException>(() => pipe.Session.Fines.ReadNew(oldReceipt));
        using var receipt = pipe.Session.Fines.Subscribe();
        Check.Equal(0, pipe.Session.Fines.ReadNew(receipt).Count);
    }
}

static void VerifyPublishedFrame(GameInputSession session, GameInputSession.PublishedFrame expected, bool available)
{
    for (var query = 0; query < 16; query++)
    {
        Check.Same(expected, session.FrameSnapshot);
        Check.Same(expected.Frame, session.Frame);
        Check.Equal(available, session.GetGameAvailability());
    }
}

static void AvailabilityAndIndices()
{
    using var pipe = new GamePipeSession();
    var session = pipe.Session;
    using var receipt = session.Fines.Subscribe();
    pipe.Connect();
    pipe.Enqueue(GameSample.Full());
    session.SynchronizeFrame();
    var original = Check.Present(session.Frame);
    Check.Equal(new Reported<GameConfiguration?>(true, null), original.Job);
    Check.Equal(0, Check.Present(original.Controls.Value).Attributes.Count);
    Check.Equal(false, original.Telemetry.TruckEngineEnabled.Known);
    Check.Equal(0f, original.Telemetry.JobCargoDamage.Value);
    Check.Equal(13.25f, original.Truck.Value!.Attributes[new(0x22, 13)]);
    Check.Equal(113.25f, original.Trailer(0).Value!.Attributes[new(0x22, 13)]);
    Check.Equal(1013.25f, original.Trailer(9).Value!.Attributes[new(0x22, 13)]);
    Check.Equal(11.25f, original.Telemetry.TrailerWheelAngularVelocity(0, 13).Value);
    Check.Equal(77.25f, original.Telemetry.TrailerWheelAngularVelocity(9, 13).Value);

    pipe.Enqueue(GameSample.Event(0x20));
    pipe.Enqueue(GameSample.EmptyJob());
    session.SynchronizeFrame();
    var empty = Check.Present(session.Frame);
    Check.Equal(0, Check.Present(empty.Job.Value).Attributes.Count);
    Check.Equal(0f, empty.Telemetry.JobCargoDamage.Value);
    var eventTelemetry = session.Fines.ReadNew(receipt).Single().Telemetry;
    pipe.Enqueue(GameSample.Cargo(available: false));
    session.SynchronizeFrame();
    Check.Equal(new Reported<float?>(true, null), Check.Present(session.Frame).Telemetry.JobCargoDamage);
    pipe.Enqueue(GameSample.Cargo(available: true));
    session.SynchronizeFrame();
    Check.Equal(new Reported<float?>(true, 0), Check.Present(session.Frame).Telemetry.JobCargoDamage);
    Check.Equal(new Reported<float?>(true, 0), original.Telemetry.JobCargoDamage);
    Check.Equal(new Reported<float?>(true, 0), eventTelemetry.JobCargoDamage);

    pipe.Enqueue(GameSample.ChangeVehicles("Truck", 20));
    session.SynchronizeFrame();
    var twenty = Check.Present(session.Frame);
    Check.Equal(20u, twenty.Trailer(0).Value!.Attributes[new(0x1E)]);
    Check.Equal(119.25f, twenty.Trailer(0).Value!.Attributes[new(0x22, 19)]);
    Check.Equal(false, twenty.Telemetry.TrailerWheelAngularVelocity(0, 19).Known);
    pipe.Enqueue(GameSample.ChangeVehicles("Truck", null));
    session.SynchronizeFrame();
    Check.Equal(new Reported<GameConfiguration?>(true, null), Check.Present(session.Frame).Trailer(0));
    pipe.Enqueue(GameSample.ChangeVehicles("Truck", 6));
    session.SynchronizeFrame();
    var six = Check.Present(session.Frame);
    Check.Equal(6u, six.Trailer(0).Value!.Attributes[new(0x1E)]);
    Check.Equal(false, six.Trailer(0).Value!.Attributes.ContainsKey(new(0x22, 13)));
    Check.Equal(11.25f, six.Telemetry.TrailerWheelAngularVelocity(0, 13).Value);
    Check.Equal(119.25f, twenty.Trailer(0).Value!.Attributes[new(0x22, 19)]);

    pipe.Enqueue(GameSample.UnavailableLists());
    session.SynchronizeFrame();
    var unavailable = Check.Present(session.Frame);
    Check.Equal(new Reported<IReadOnlyList<GameRouteNode>?>(true, null), unavailable.Route);
    Check.Equal(new Reported<IReadOnlyList<GameLight>?>(true, null), unavailable.GetLights(new(101, 1)));
    pipe.Enqueue(GameSample.EmptyLists());
    session.SynchronizeFrame();
    var emptyLists = Check.Present(session.Frame);
    Check.Equal(0, Check.Present(emptyLists.Route.Value).Count);
    Check.Equal(0, Check.Present(emptyLists.LightGroups.Value).Count);
}

static void Events(IEnumerable<byte[]>? messages = null)
{
    using var pipe = new GamePipeSession();
    var session = pipe.Session;
    using var fines = session.Fines.Subscribe();
    using var tolls = session.Tolls.Subscribe();
    using var ferries = session.Ferries.Subscribe();
    using var trains = session.Trains.Subscribe();
    using var cancellations = session.JobCancellations.Subscribe();
    using var deliveries = session.JobDeliveries.Subscribe();
    pipe.Connect();
    messages ??= new[] { GameSample.Full() }
        .Concat(new byte[] { 32, 33, 34, 35, 36, 37, 32 }.Select(type => GameSample.Event(type)))
        .Append(GameSample.NextFrame());
    foreach (var message in messages)
        pipe.Enqueue(message);
    session.SynchronizeFrame();
    var frame = Check.Present(session.Frame);
    var fineEvents = session.Fines.ReadNew(fines);
    Check.Equal(2, fineEvents.Count);
    foreach (var fine in fineEvents)
    {
        Check.Equal(-5000000015L, fine.Amount);
        Check.Equal("fine.offence-16", fine.Offence);
    }
    var toll = session.Tolls.ReadNew(tolls).Single();
    var ferry = session.Ferries.ReadNew(ferries).Single();
    var train = session.Trains.ReadNew(trains).Single();
    var cancelled = session.JobCancellations.ReadNew(cancellations).Single();
    var delivered = session.JobDeliveries.ReadNew(deliveries).Single();
    Check.Equal(-5000000015L, toll.Amount);
    var crossing = (-5000000015L, "source.id-16", "target.id-17", "source.name-18", "target.name-19");
    Check.Equal(crossing, (ferry.Amount, ferry.SourceId, ferry.TargetId, ferry.SourceName, ferry.TargetName));
    Check.Equal(crossing, (train.Amount, train.SourceId, train.TargetId, train.SourceName, train.TargetName));
    Check.Equal(-5000000015L, cancelled.Penalty);
    Check.Equal((-5000000015L, -16, 17.25f, 18.25f, 19u, false, true),
        (delivered.Revenue, delivered.Experience, delivered.CargoDamage, delivered.DistanceKm,
            delivered.DeliveryTime, delivered.AutoParkUsed, delivered.AutoLoadUsed));
    foreach (var item in ((IEnumerable<GameEvent>)fineEvents).Concat([toll, ferry, train, cancelled, delivered]))
    {
        Check.Equal(101ul, item.SimulationTime);
        Check.Equal((100ul, false, 90ul, 110ul, 10f), Scalars(item.Telemetry));
    }
    Check.Equal((101ul, false, 91ul, 111ul, 11f), Scalars(frame.Telemetry));
}

static void Pressure()
{
    using var pipe = new GamePipeSession();
    var session = pipe.Session;
    pipe.Connect();
    pipe.Enqueue(GameSample.Full(pressure: true));
    Check.Equal<GameState?>(null, pipe.DynamicState);
    Check.Equal<GameInputFrame?>(null, session.Frame);
    var copies = 0;
    ReceiverObservations.Copying = () => copies++;

    session.SynchronizeFrame();
    var dynamic = Check.Present(pipe.DynamicState);
    var first = Check.Present(session.Frame);
    var before = GC.GetAllocatedBytesForCurrentThread();
    var started = Stopwatch.GetTimestamp();
    session.SynchronizeFrame();
    var elapsed = Stopwatch.GetElapsedTime(started);
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    var second = Check.Present(session.Frame);
    Console.WriteLine($"Pressure frame copy: {elapsed.TotalMicroseconds:F1} us, {allocated:N0} bytes.");
    Check.Equal(2, copies);
    Check.Distinct(first, second);
    foreach (var frame in new[] { first, second })
    {
        Check.Equal(6001, Check.Present(frame.Route.Value).Count);
        Check.Equal(41, Check.Present(frame.Lights.Value).Count);
        Check.Equal((50ul, false, 40ul, 60ul), (frame.Telemetry.SimulationTime, frame.Telemetry.Paused,
            frame.Telemetry.PausedSimulationTime, frame.Telemetry.RenderTime));
        Check.Equal(dynamic.Game, frame.Game);
        Check.Distinct(dynamic.Game, frame.Game);
        Check.Distinct(dynamic.Telemetry.Channels, frame.Telemetry.Channels);
        Check.Distinct(dynamic.Route.Value, frame.Route.Value);
        Check.Distinct(dynamic.Lights.Value, frame.Lights.Value);
        Check.Sequence(Check.Present(dynamic.Telemetry.Channels), Check.Present(frame.Telemetry.Channels));
        Check.Sequence(Check.Present(dynamic.Route.Value), Check.Present(frame.Route.Value));
        Check.Sequence(Check.Present(dynamic.Lights.Value), Check.Present(frame.Lights.Value));
        CheckConfiguration(dynamic.Job.Value, frame.Job.Value);
        CheckConfiguration(dynamic.Vehicles![0], frame.Truck.Value);
        CheckConfiguration(dynamic.Vehicles[11], frame.Controls.Value);
        CheckConfiguration(dynamic.Vehicles[12], frame.Shifter.Value);
        for (int trailer = 0; trailer < 10; trailer++)
            CheckConfiguration(dynamic.Vehicles[(byte)(trailer + 1)], frame.Trailer(trailer).Value);
    }
    Check.Distinct(first.Telemetry.Channels, second.Telemetry.Channels);
    Check.Distinct(first.Route.Value, second.Route.Value);
    Check.Distinct(first.Lights.Value, second.Lights.Value);
    CheckConfiguration(first.Job.Value, second.Job.Value);
    CheckConfiguration(first.Truck.Value, second.Truck.Value);
    CheckConfiguration(first.Controls.Value, second.Controls.Value);
    CheckConfiguration(first.Shifter.Value, second.Shifter.Value);
    for (int trailer = 0; trailer < 10; trailer++)
        CheckConfiguration(first.Trailer(trailer).Value, second.Trailer(trailer).Value);

    var fields = GameSample.Channels().ToArray();
    Check.Equal(106, fields.Length);
    foreach (var field in fields)
    {
        var name = field.Id switch
        {
            3 => "Placement",
            4 => "Speed",
            _ => string.Concat(field.Name.Split('.', '_').Select(CultureInfo.InvariantCulture.TextInfo.ToTitleCase))
        };
        var type = typeof(GameTelemetry);
        var property = type.GetProperty(name);
        var method = type.GetMethod(name);
        Check.Equal(field.Trailer || field.IndexCount != 0, method is not null);
        var reportedType = Check.Present(property?.PropertyType ?? method?.ReturnType);
        var channelType = typeof(Nullable<>).MakeGenericType(GameSample.Value(field.Type, 0).GetType());
        Check.Equal(typeof(Reported<>).MakeGenericType(channelType), reportedType);
        if (property is not null)
            Check.Equal<MethodInfo?>(null, property.SetMethod);
        var trailers = field.Trailer ? 10 : 1;
        for (byte trailer = 0; trailer < trailers; trailer++)
        {
            for (uint index = 0; index < Math.Max(1u, field.IndexCount); index++)
            {
                var parameters = new List<object>();
                if (field.Trailer)
                    parameters.Add(trailer);
                if (field.IndexCount != 0)
                    parameters.Add(index);
                var reported = property is not null
                    ? property.GetValue(second.Telemetry)
                    : method!.Invoke(second.Telemetry, parameters.ToArray());
                Check.Equal(true, reportedType.GetProperty("Known")!.GetValue(reported));
                Check.Equal(GameSample.Value(field.Type, GameSample.Seed(field.Id, trailer, index)),
                    reportedType.GetProperty("Value")!.GetValue(reported));
            }
        }
    }

    using var receipt = session.Fines.Subscribe();
    for (var speed = 201; speed <= 230; speed++)
        pipe.Enqueue(GameSample.ChangeSpeed(speed));
    Check.Equal(2, copies);
    Check.Same(second, session.Frame);
    Check.Equal(400.25f, dynamic.Telemetry.Speed.Value);
    Check.Equal(0, session.Fines.ReadNew(receipt).Count);
    session.SynchronizeFrame();
    Check.Equal(3, copies);
    Check.Equal(230f, Check.Present(session.Frame).Telemetry.Speed.Value);
    Check.Equal(400.25f, second.Telemetry.Speed.Value);
    Check.Same(dynamic, pipe.DynamicState);

    static void CheckConfiguration(GameConfiguration? left, GameConfiguration? right)
    {
        var oldAttributes = Check.Present(left).Attributes;
        var newAttributes = Check.Present(right).Attributes;
        Check.Distinct(oldAttributes, newAttributes);
        Check.Sequence(oldAttributes, newAttributes);
    }
}

static void StopWhileConnecting()
{
    using var pipe = new GamePipeSession();
    pipe.Session.SynchronizeFrame();
    Check.Wait(pipe.RequestStop());
}

static void StopWhileReading()
{
    using var pipe = new GamePipeSession();
    pipe.Connect();
    pipe.Enqueue(GameSample.Full());
    using var waiting = new ManualResetEventSlim();
    using var disconnected = new ManualResetEventSlim();
    ReceiverObservations.WaitingForReceiver = () =>
    {
        Check.Equal(true, pipe.Stopping.IsCancellationRequested);
        waiting.Set();
    };
    ReceiverObservations.Enqueuing = kind =>
    {
        if (kind == GamePipeInputKind.Disconnected)
            Check.Wait(waiting);
    };
    ReceiverObservations.Disconnected = disconnected.Set;
    Check.Wait(pipe.RequestStop());
    Check.Equal(true, disconnected.IsSet);
    Check.Equal<GameInputFrame?>(null, pipe.Session.Frame);
}

static void StopWhileEnqueueWaits()
{
    using var pipe = new GamePipeSession();
    pipe.Connect();
    pipe.Enqueue(GameSample.Full());
    using var locked = new ManualResetEventSlim();
    using var released = new ManualResetEventSlim();
    using var enqueuing = new ManualResetEventSlim();
    using var waiting = new ManualResetEventSlim();
    using var disconnected = new ManualResetEventSlim();
    ReceiverObservations.TakingBatch = () =>
    {
        locked.Set();
        Check.Wait(released);
    };
    ReceiverObservations.Enqueuing = kind =>
    {
        if (kind == GamePipeInputKind.Message)
            enqueuing.Set();
    };
    ReceiverObservations.Disconnected = disconnected.Set;
    ReceiverObservations.WaitingForReceiver = waiting.Set;
    var frame = Task.Run(pipe.Session.SynchronizeFrame);
    Task? stopped = null;
    try
    {
        Check.Wait(locked);
        pipe.Send(GameSample.ChangeSpeed(15));
        Check.Wait(enqueuing);
        stopped = pipe.RequestStop();
        Check.Wait(waiting);
        Check.Equal(true, pipe.Stopping.IsCancellationRequested);
        Check.Equal(false, stopped.IsCompleted);
    }
    finally
    {
        released.Set();
        Check.Wait(frame);
    }
    Check.Wait(stopped!);
    pipe.ExpectEnqueued(0x11);
    Check.Equal(true, disconnected.IsSet);
    Check.Equal<GameInputFrame?>(null, pipe.Session.Frame);
}

static string ConfigName(Reported<GameConfiguration?> config) =>
    (string)Check.Present(config.Value).Attributes[new(0x0A)];

static IEnumerable<T> Drain<T>(IEnumerator<T> enumerator)
{
    while (enumerator.MoveNext())
        yield return enumerator.Current;
}

static (ulong Time, bool Paused, ulong PausedTime, ulong RenderTime, float? Speed) Scalars(GameTelemetry telemetry) =>
    (telemetry.SimulationTime, telemetry.Paused, telemetry.PausedSimulationTime, telemetry.RenderTime, telemetry.Speed.Value);
