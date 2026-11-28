using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static WorksheetDatePeriod? ReadDatePeriod(string? token) => token switch
    {
        "yesterday" => WorksheetDatePeriod.Yesterday, "today" => WorksheetDatePeriod.Today, "tomorrow" => WorksheetDatePeriod.Tomorrow,
        "last7Days" => WorksheetDatePeriod.LastSevenDays,
        "lastWeek" => WorksheetDatePeriod.LastWeek, "thisWeek" => WorksheetDatePeriod.ThisWeek, "nextWeek" => WorksheetDatePeriod.NextWeek,
        "lastMonth" => WorksheetDatePeriod.LastMonth, "thisMonth" => WorksheetDatePeriod.ThisMonth, "nextMonth" => WorksheetDatePeriod.NextMonth,
        _ => null
    };

    private static void WriteDatePeriod(XElement rule, WorksheetDatePeriod period, CellAddress origin)
    {
        string day = $"FLOOR({origin},1)";
        string week = "TODAY()-WEEKDAY(TODAY())+1";
        var (token, formula) = period switch
        {
            WorksheetDatePeriod.Yesterday => ("yesterday", $"{day}=TODAY()-1"),
            WorksheetDatePeriod.Today => ("today", $"{day}=TODAY()"),
            WorksheetDatePeriod.Tomorrow => ("tomorrow", $"{day}=TODAY()+1"),
            WorksheetDatePeriod.LastSevenDays => ("last7Days", Between("TODAY()-6", "TODAY()+1")),
            WorksheetDatePeriod.LastWeek => ("lastWeek", Between(week + "-7", week)),
            WorksheetDatePeriod.ThisWeek => ("thisWeek", Between(week, week + "+7")),
            WorksheetDatePeriod.NextWeek => ("nextWeek", Between(week + "+7", week + "+14")),
            WorksheetDatePeriod.LastMonth => ("lastMonth", SameMonth("EDATE(TODAY(),-1)")),
            WorksheetDatePeriod.ThisMonth => ("thisMonth", SameMonth("TODAY()")),
            WorksheetDatePeriod.NextMonth => ("nextMonth", SameMonth("EDATE(TODAY(),1)")),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
        rule.SetAttributeValue("type", "timePeriod");
        rule.SetAttributeValue("timePeriod", token);
        rule.Add(new XElement(S + "formula", formula));

        string Between(string start, string end) => $"AND({day}>={start},{day}<{end})";
        string SameMonth(string anchor) => $"AND(MONTH({origin})=MONTH({anchor}),YEAR({origin})=YEAR({anchor}))";
    }
}
