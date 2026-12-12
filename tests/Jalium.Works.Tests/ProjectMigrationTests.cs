using System.Text;
using Jalium.Works.Project;

namespace Jalium.Works.Tests;

public sealed class ProjectMigrationTests
{
    private const string Xml = """
        <Project xmlns="http://schemas.microsoft.com/project">
          <Name>上线</Name><StartDate>2026-11-02T08:00:00</StartDate><MinutesPerDay>480</MinutesPerDay>
          <Tasks>
            <Task><UID>0</UID><OutlineLevel>0</OutlineLevel><Name>项目摘要</Name></Task>
            <Task><UID>7</UID><OutlineLevel>1</OutlineLevel><Name>版本</Name></Task>
            <Task><UID>1</UID><OutlineLevel>2</OutlineLevel><Name>设计</Name><Duration>PT16H0M0S</Duration>
              <PercentComplete>50</PercentComplete><Notes>已评审</Notes><ActualWork>PT4H0M0S</ActualWork>
              <ConstraintType>4</ConstraintType><ConstraintDate>2026-11-03T09:00:00</ConstraintDate>
              <Start>2026-11-02T08:00:00</Start>
              <Baseline><Number>0</Number><Start>2026-11-02</Start><Finish>2026-11-03</Finish><Cost>750.50</Cost></Baseline>
              <Baseline><Number>2</Number><Start>2026-11-02</Start></Baseline>
            </Task>
            <Task><UID>2</UID><OutlineLevel>2</OutlineLevel><Name>交付</Name><Milestone>1</Milestone>
              <PredecessorLink><PredecessorUID>1</PredecessorUID><Type>1</Type><LinkLag>4800</LinkLag></PredecessorLink>
              <ConstraintType>7</ConstraintType><ConstraintDate>2026-11-10</ConstraintDate>
            </Task>
          </Tasks>
          <Resources><Resource><UID>5</UID><Name>乔</Name><StandardRate>100</StandardRate><CalendarUID>9</CalendarUID></Resource></Resources>
          <Assignments><Assignment><UID>1</UID><TaskUID>1</TaskUID><ResourceUID>5</ResourceUID><Units>0.5</Units></Assignment></Assignments>
          <VBAProject>ignored-text</VBAProject>
        </Project>
        """;

    private const string Json = """
        {
          "plan":{"id":"P","title":"新版本"},
          "buckets":{"value":[{"id":"R","planId":"P","name":"发布","orderHint":"b"},{"id":"D","name":"设计","orderHint":"a"}]},
          "users":{"alice":"小乔"},"categoryDescriptions":{"category1":"体验"},
          "tasks":[
            {"planId":"P","id":"T2","bucketId":"R","orderHint":"b","title":"交付","priority":3},
            {"planId":"P","id":"T1","bucketId":"R","orderHint":"a","title":"测试","percentComplete":50,
             "startDateTime":"2026-11-02T00:15:00+08:00","dueDateTime":"2026-11-06T18:00:00Z",
             "assignments":{"alice":{}},"appliedCategories":{"category1":true,"category2":false},
             "details":{"id":"T1","description":"先验收","references":{"external":{}},
               "checklist":{"c":{"title":"最终验收","orderHint":"2"},"b":{"title":"试运行","orderHint":"1","isChecked":true}}}}
          ]
        }
        """;

    private static ProjectMigration Preview(string content, ProjectImportFormat format = ProjectImportFormat.ProjectXml)
        => ProjectSdk.PreviewMigration(Encoding.UTF8.GetBytes(content), format);

    [Fact]
    public void Project_xml_rebuilds_outline_assignments_links_costs_and_records_individual_losses()
    {
        var result = Preview(Xml);
        var s = Assert.IsType<ProjectSchedule>(result.Schedule);
        Assert.Equal("上线", s.Plan.Name);
        Assert.Equal(3, s.Rows.Length);
        Assert.True(s.Rows[0].Summary);
        Assert.Equal("1.1", s.Rows[1].Outline);
        Assert.Equal(new DateOnly(2026, 11, 3), s.Rows[1].Start);
        Assert.Equal(new DateOnly(2026, 11, 6), s.Rows[2].Finish);
        Assert.Equal(1, Assert.Single(s.Plan.Links).Lag);
        Assert.Equal(800m, s.Budget);
        Assert.Equal(750.50m, Assert.Single(Assert.Single(s.Plan.Baselines).Entries).Cost);
        Assert.Equal(4m, s.Rows[1].Task.ActualHours);
        Assert.Equal("已评审", s.Rows[1].Task.Card.Notes);
        Assert.Contains(result.Issues, i => i.Location == "任务 1" && i.Field == "开始日期");
        Assert.Contains(result.Issues, i => i.Location == "任务 2" && i.Field == "约束");
        Assert.Contains(result.Issues, i => i.Location == "任务 1" && i.Field == "基线" && i.Message.Contains('2'));
        Assert.Contains(result.Issues, i => i.Location == "资源 5" && i.Field == "资源日历");
        Assert.Contains(result.Issues, i => i.Field == "宏" && i.Severity == MigrationSeverity.Loss);
        Assert.DoesNotContain(result.Issues, i => i.Message.Contains("ignored-text"));
    }

    [Fact]
    public void Inherited_calendars_keep_workweeks_shifts_and_resource_only_exceptions()
    {
        const string source = """
            <Project xmlns="http://schemas.microsoft.com/project">
              <StartDate>2026-11-02</StartDate><CalendarUID>4</CalendarUID>
              <Calendars>
                <Calendar><UID>9</UID><BaseCalendarUID>4</BaseCalendarUID><Name>设计组</Name>
                  <Exceptions><Exception><Type>1</Type><Occurrences>1</Occurrences>
                    <TimePeriod><FromDate>2026-11-03T00:00:00</FromDate><ToDate>2026-11-03T23:59:00</ToDate></TimePeriod>
                    <DayWorking>0</DayWorking>
                  </Exception></Exceptions>
                </Calendar>
                <Calendar><UID>4</UID><Name>产品团队</Name><BaseCalendarUID>-1</BaseCalendarUID>
                  <WeekDays>
                    <WeekDay><DayType>2</DayType><DayWorking>0</DayWorking></WeekDay>
                    <WeekDay><DayType>7</DayType><DayWorking>1</DayWorking>
                      <WorkingTimes>
                        <WorkingTime><FromTime>08:00:00</FromTime><ToTime>12:00:00</ToTime></WorkingTime>
                        <WorkingTime><FromTime>13:00:00</FromTime><ToTime>17:00:00</ToTime></WorkingTime>
                      </WorkingTimes>
                    </WeekDay>
                  </WeekDays>
                </Calendar>
              </Calendars>
              <Tasks>
                <Task><UID>1</UID><Name>联调</Name><Duration>PT8H</Duration></Task>
                <Task><UID>2</UID><Name>设计</Name><Duration>PT8H</Duration></Task>
                <Task><UID>3</UID><Name>评审</Name><CalendarUID>9</CalendarUID><Duration>PT8H</Duration></Task>
              </Tasks>
              <Resources><Resource><UID>1</UID><Name>设计组</Name><CalendarUID>9</CalendarUID></Resource></Resources>
              <Assignments><Assignment><TaskUID>2</TaskUID><ResourceUID>1</ResourceUID></Assignment></Assignments>
            </Project>
            """;
        var preview = Preview(source);
        var s = Assert.IsType<ProjectSchedule>(preview.Schedule);
        Assert.Equal(8, s.Plan.Calendar.Hours(new DateOnly(2026, 11, 7)));
        Assert.Equal(new DateOnly(2026, 11, 3), s.Rows[0].Start);
        Assert.Equal(new DateOnly(2026, 11, 4), s.Rows[1].Start);
        Assert.Equal(s.Rows[1].Start, s.Rows[2].Start);
        Assert.DoesNotContain(preview.Issues, i => i.Severity == MigrationSeverity.Loss);
        var repeated = Preview(source.Replace("<Type>1</Type>", "<Type>6</Type>"));
        Assert.True(repeated.CanSave);
        Assert.Contains(repeated.Issues, i => i.Location == "日历 9" && i.Field == "工作日历");
        Assert.Contains(repeated.Issues, i => i.Location == "资源 1" && i.Field == "资源日历");
        Assert.Contains(repeated.Issues, i => i.Location == "任务 3" && i.Field == "任务日历");
        Assert.False(Preview(source.Replace(">-1</BaseCalendarUID>", ">9</BaseCalendarUID>")).CanSave);
    }

    [Theory]
    [InlineData(0, LinkType.FinishFinish)]
    [InlineData(1, LinkType.FinishStart)]
    [InlineData(2, LinkType.StartFinish)]
    [InlineData(3, LinkType.StartStart)]
    public void Xml_links_map_by_explicit_source_values(int code, LinkType kind)
    {
        var result = Preview(Xml.Replace("<Type>1</Type>", $"<Type>{code}</Type>").Replace(">4800<", ">-4800<"));
        var link = Assert.Single(Assert.IsType<ProjectSchedule>(result.Schedule).Plan.Links);
        Assert.Equal(kind, link.Type);
        Assert.Equal(-1, link.Lag);
    }

    [Fact]
    public void Planner_snapshot_preserves_card_order_identity_assignments_and_source_local_dates()
    {
        var result = Preview(Json, ProjectImportFormat.PlannerJson);
        var s = Assert.IsType<ProjectSchedule>(result.Schedule);
        var board = ProjectSdk.Board(s);
        Assert.Equal("设计", board[1].Name);
        Assert.Equal("发布", board[2].Name);
        var item = board[2].Items[0];
        Assert.Equal("测试", item.Task.Name);
        Assert.Equal("小乔", Assert.Single(item.Assignees).Name);
        Assert.Equal("体验", Assert.Single(item.Task.Card.Labels));
        Assert.Equal("先验收", item.Task.Card.Notes);
        Assert.Equal("试运行", item.Task.Card.Checklist[0].Text);
        Assert.True(item.Task.Card.Checklist[0].Completed);
        Assert.Equal(new DateOnly(2026, 11, 2), item.Schedule.Start);
        Assert.Equal(new DateOnly(2026, 11, 6), item.Task.Deadline);
        Assert.Equal(700, board[2].Items[1].Task.Priority);
        Assert.Contains(result.Issues, i => i.Field == "外部附件");
        var replay = Preview(Json, ProjectImportFormat.PlannerJson).Schedule!.Plan;
        Assert.Equal(s.Plan.Id, replay.Id);
        Assert.Equal(item.Task.Id, replay.Tasks[0].Id);
        Assert.Equal(item.Assignees[0].Id, replay.Resources[0].Id);
    }

    [Fact]
    public void Graph_list_can_stand_alone_but_incomplete_pages_and_mixed_plans_are_blocked()
    {
        const string collection = """{"value":[{"id":"T","planId":"P","title":"交付","bucketId":"A","checklistItemCount":1}]}""";
        var preview = Preview(collection, ProjectImportFormat.PlannerJson);
        Assert.True(preview.CanSave);
        Assert.Contains(preview.Issues, i => i.Field == "检查清单");
        foreach (var input in new[] { collection.Replace("\"value\"", "\"@odata.nextLink\":\"external\",\"value\""),
            Json.Replace("\"planId\":\"P\",\"id\":\"T2\"", "\"planId\":\"Q\",\"id\":\"T2\""),
            Json.Replace("\"id\":\"T2\"", "\"id\":\"T1\""), """{"tasks":[],"tasks":[]}""", """{"value":[null]}""" })
            Assert.False(Preview(input, ProjectImportFormat.PlannerJson).CanSave);
    }

    [Fact]
    public void Invalid_structure_unknown_formats_and_dtd_do_not_create_partial_plans()
    {
        foreach (string input in new[] { "<Project/>", "<!DOCTYPE Project [<!ENTITY test 'x'>]>" + Xml,
            Xml.Replace("<UID>2", "<UID>1"), Xml.Replace("PT16H", "broken"),
            Xml.Replace("Level>2", "Level>4"), Xml.Replace("480</Minutes", "0</Minutes") })
        {
            var result = Preview(input);
            Assert.Null(result.Schedule);
            Assert.Equal(MigrationSeverity.Blocked, result.Issues[0].Severity);
        }
        Assert.Throws<OperationCanceledException>(() =>
            ProjectSdk.PreviewMigration(default, ProjectImportFormat.ProjectXml, new CancellationToken(true)));
    }

    [Fact]
    public async Task Preview_and_export_do_not_overwrite_or_modify_any_input()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"works-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "source.xml"), dest = Path.Combine(dir, "new.jplan"), report = Path.Combine(dir, "report.txt");
        try
        {
            await File.WriteAllTextAsync(path, Xml);
            var result = await ProjectSdk.PreviewMigrationAsync(path);
            Assert.Single(Directory.GetFiles(dir));
            await Assert.ThrowsAsync<ArgumentException>(() => result.SaveCopyAsync(path));
            await result.SaveCopyAsync(dest);
            await result.SaveReportAsync(report);
            await Assert.ThrowsAsync<IOException>(() => result.SaveCopyAsync(dest));
            await Assert.ThrowsAsync<IOException>(() => result.SaveReportAsync(report));
            Assert.Equal(Xml, await File.ReadAllTextAsync(path));
            Assert.Contains("资源日历", await File.ReadAllTextAsync(report));
            Assert.Equal(3, (await ProjectSdk.OpenAsync(dest)).Current.Rows.Length);
            var blocked = ProjectSdk.PreviewMigration(default, ProjectImportFormat.Mpp);
            Assert.False(blocked.CanSave);
            Assert.Equal(5, blocked.Issues.Length);
            await Assert.ThrowsAsync<InvalidOperationException>(() => blocked.SaveCopyAsync(dest));
        }
        finally
        {
            File.Delete(path);
            File.Delete(dest);
            File.Delete(report);
            Directory.Delete(dir);
        }
    }
}
