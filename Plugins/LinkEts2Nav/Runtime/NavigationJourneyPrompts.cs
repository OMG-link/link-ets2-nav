using System.Globalization;
using LinkEts2Nav.Core;
namespace LinkEts2Nav.Runtime;

public static class NavigationJourneyPrompts
{
    public static string Format(NavigationJourneyNoticeKind kind,double worldMeters,double realSeconds)
        => Utterance(kind,worldMeters,realSeconds).Text;

    internal static SpeechUtterance Utterance(NavigationJourneyNoticeKind kind,double worldMeters,double realSeconds)
    {
        if(!double.IsFinite(worldMeters)||worldMeters<0||!double.IsFinite(realSeconds)||realSeconds<0)
            throw new ArgumentOutOfRangeException(nameof(worldMeters));
        string distance;
        bool kilometersUnit=worldMeters>=1000;
        if(!kilometersUnit)
        {
            int meters=(int)Math.Round(worldMeters/10,MidpointRounding.AwayFromZero)*10;
            if(worldMeters>0)meters=Math.Max(10,meters);
            distance=Chinese(meters);
        }
        else
        {
            double km=Math.Round(worldMeters/1000,1,MidpointRounding.AwayFromZero);
            string[] parts=km.ToString("0.#",CultureInfo.InvariantCulture).Split('.');
            int whole=int.Parse(parts[0],CultureInfo.InvariantCulture);
            string kilometers=Chinese(whole);
            if(parts.Length>1)kilometers+="点"+Chinese(int.Parse(parts[1],CultureInfo.InvariantCulture));
            else if(whole==2)kilometers="两";
            distance=kilometers;
        }
        int minutes=checked((int)Math.Ceiling(realSeconds/60));
        if(worldMeters>0)minutes=Math.Max(1,minutes);
        string duration=minutes==2?"两":Chinese(minutes);
        string heading=kind==NavigationJourneyNoticeKind.Start?JourneySpeechText.Start:JourneySpeechText.Replan;
        var clauses=new JourneySpeechText(heading,distance,kilometersUnit,duration);
        return new(heading+clauses.DistanceClause+clauses.TimeClause,
            new(Journey:new(heading,distance,kilometersUnit,duration,worldMeters,realSeconds)));
    }
    private static string Chinese(int n)=>JourneySpeechText.FormattedNumber(n);
}
