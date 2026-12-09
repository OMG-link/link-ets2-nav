using LinkEts2Nav.Core;

namespace LinkEts2Nav.Runtime;

public static class FerryNavigationPrompts
{
    public const string Generic="进入码头，按导航方向乘坐轮渡";

    public static NamedSpeech Passage(string from,string to)
        =>new("进入",from,"的轮渡",Generic,"码头，乘坐前往",to);
}
