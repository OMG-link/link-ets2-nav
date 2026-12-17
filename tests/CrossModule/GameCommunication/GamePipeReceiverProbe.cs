namespace LinkEts2Nav.Input;

internal sealed partial class GamePipeReceiver
{
    internal Action<int>? IncompleteMessageRead { get; init; }

    partial void OnIncompleteMessageRead(int length) => IncompleteMessageRead?.Invoke(length);
}
