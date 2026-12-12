using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Project;

internal sealed partial class ProjectImport
{
    private readonly Dictionary<int, WorkCalendar?> calendarMap = [];
    private int calendarReferences;
    private int exceptionDates;

    private WorkCalendar? CalendarFor(XElement source, string field)
    {
        int id = Number(source, "CalendarUID", -1);
        if (id < 0) return null;
        if (calendarMap.GetValueOrDefault(id) is not { } calendar)
        {
            Loss(XmlLocation(source), field, $"日历 {id} 不存在或无法按日转换，改用上级工作周。");
            return null;
        }
        // The plan stores calendars by value. Bound expansion when one large calendar is shared by many tasks.
        calendarReferences += calendar.Exceptions.Count;
        if (calendarReferences > 500_000) throw new InvalidDataException("展开后的日历例外过多，请拆分源计划。");
        return calendar;
    }

    private void ReadCalendars(XElement root, WorkCalendar standard)
    {
        var definitions = new Dictionary<int, XElement>();
        foreach (var calendar in root.Element(P + "Calendars")?.Elements(P + "Calendar") ?? [])
            if (Uid(calendar) < 0 || definitions.Count == 4096 || !definitions.TryAdd(Uid(calendar), calendar))
                throw new InvalidDataException("日历编号缺失、重复或日历数量超过 4,096。");
        var path = new HashSet<int>();
        foreach (int id in definitions.Keys) Resolve(id);

        WorkCalendar? Resolve(int id)
        {
            token.ThrowIfCancellationRequested();
            if (calendarMap.TryGetValue(id, out var known)) return known;
            if (!definitions.TryGetValue(id, out var calendar)) return null;
            if (path.Count >= 32 || !path.Add(id))
                throw new InvalidDataException($"日历 {id} 存在循环继承或继承层级过深。");
            string location = $"日历 {id}";
            int parent = Number(calendar, "BaseCalendarUID", -1);
            var basis = parent < 0 ? standard : Resolve(parent);
            if (basis is null) Loss(location, "基础日历", $"无法还原依赖的日历 {parent}。");
            else
            {
                try { basis = ConvertCalendar(calendar, basis, location); }
                catch (InvalidDataException error)
                {
                    Loss(location, "工作日历", error.Message);
                    basis = null;
                }
            }
            path.Remove(id);
            return calendarMap[id] = basis;
        }
    }

    private WorkCalendar ConvertCalendar(XElement element, WorkCalendar basis, string location)
    {
        if (element.Element(P + "WorkWeeks")?.HasElements == true)
            throw new InvalidDataException("存在分时段工作周，无法合并为单个工作周。");
        var hours = new decimal[7];
        foreach (var d in basis.WorkingDays) hours[(int)d] = basis.HoursPerDay;
        var seen = new HashSet<int>();
        var exceptions = basis.Exceptions.ToBuilder();
        foreach (var day in element.Element(P + "WeekDays")?.Elements(P + "WeekDay") ?? [])
        {
            int kind = Number(day, "DayType", -1);
            if (kind == 0) { AddException(day); continue; }
            if (kind is < 1 or > 7 || !seen.Add(kind))
                throw new InvalidDataException("星期类型缺失、重复或无效。");
            hours[kind - 1] = DayHours(day, basis.HoursPerDay);
        }
        var daily = hours.Where(h => h > 0).Distinct().ToArray();
        if (daily.Length != 1)
            throw new InvalidDataException("工作日为空或每日工时不同，无法用统一日工时表示。");
        foreach (var exception in element.Element(P + "Exceptions")?.Elements(P + "Exception") ?? [])
            AddException(exception);
        if (element.Descendants(P + "WorkingTime").Any())
            Notice(location, "班次", "已合计每日工作时长，未保留日内班次的起止时刻。");
        return new(Field(element, "Name") ?? location,
            [.. Enum.GetValues<DayOfWeek>().Where(d => hours[(int)d] > 0)], daily[0], exceptions.ToImmutable());

        void AddException(XElement x)
        {
            if (x.Element(P + "TimePeriod") is not { } period ||
                Day(Field(period, "FromDate")) is not { } from || Day(Field(period, "ToDate")) is not { } to ||
                to < from || Number(x, "Type", 1) is not (1 or 9) || Number(x, "Period", 1) != 1 ||
                Number(x, "Occurrences", to.DayNumber - from.DayNumber + 1) != to.DayNumber - from.DayNumber + 1)
                throw new InvalidDataException("日历包含重复规则或无法确定的例外日期范围。");
            decimal value = DayHours(x, basis.HoursPerDay);
            for (int d = from.DayNumber; d <= to.DayNumber; d++)
            {
                if (++exceptionDates > 100_000) throw new InvalidDataException("日历例外总数过多。");
                exceptions[DateOnly.FromDayNumber(d)] = value;
                if (exceptions.Count > 5000) throw new InvalidDataException("单个日历的例外超过 5,000 天。");
            }
        }
    }

    private static decimal DayHours(XElement day, decimal fallback)
    {
        if (Field(day, "DayWorking") is null) throw new InvalidDataException("日历缺少是否工作标记。");
        if (!Flag(day, "DayWorking")) return 0;
        if (day.Element(P + "WorkingTimes") is not { } shifts || !shifts.HasElements) return fallback;
        long ticks = 0;
        var last = TimeOnly.MinValue;
        foreach (var shift in shifts.Elements(P + "WorkingTime"))
        {
            if (!TimeOnly.TryParse(Field(shift, "FromTime"), Invariant, out var start) ||
                !TimeOnly.TryParse(Field(shift, "ToTime"), Invariant, out var finish) ||
                finish <= start || start < last)
                throw new InvalidDataException("日内班次存在重叠、跨夜或无效时刻。");
            ticks += finish.Ticks - start.Ticks;
            last = finish;
        }
        if (ticks == 0) throw new InvalidDataException("没有可用的日内班次。");
        return ticks / (decimal)TimeSpan.TicksPerHour;
    }
}
