using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Domain.Scheduling;
using ErsatzTV.Core.Scheduling;
using ErsatzTV.Core.Scheduling.BlockScheduling;
using NUnit.Framework;
using Shouldly;

namespace ErsatzTV.Core.Tests.Scheduling.BlockScheduling;

[TestFixture]
public class BlockPlayoutFillerBuilderTests
{
    private static readonly Deco PlayoutDeco = new() { Id = 100, Name = "Playout Deco" };

    private static DecoTemplateItem Item(Deco deco, int startHour, int endHour) =>
        new()
        {
            Deco = deco,
            DecoId = deco.Id,
            StartTime = TimeSpan.FromHours(startHour),
            EndTime = TimeSpan.FromHours(endHour)
        };

    private static PlayoutReferenceData ReferenceData(params DecoTemplateItem[] items)
    {
        var playoutTemplate = new PlayoutTemplate
        {
            Template = new Template { Id = 1, Name = "Template" },
            DecoTemplate = new DecoTemplate { Id = 1, Name = "Deco Template", Items = items.ToList() },
            DaysOfWeek = AlternateScheduleSelector.AllDaysOfWeek(),
            DaysOfMonth = AlternateScheduleSelector.AllDaysOfMonth(),
            MonthsOfYear = AlternateScheduleSelector.AllMonthsOfYear()
        };

        return new PlayoutReferenceData(
            new Channel(Guid.Empty),
            PlayoutDeco,
            [],
            [playoutTemplate],
            new ProgramSchedule(),
            [],
            [],
            TimeSpan.Zero);
    }

    private static DateTimeOffset At(int hour) => new(2025, 9, 9, hour, 0, 0, TimeSpan.FromHours(-5));

    [Test]
    public void GetDecoFor_Should_Not_Select_Item_Before_Start_Time()
    {
        var deco = new Deco { Id = 1, DefaultFillerMode = DecoMode.Override };
        PlayoutReferenceData referenceData = ReferenceData(Item(deco, 6, 12));

        Option<Deco> result = BlockPlayoutFillerBuilder.GetDecoFor(referenceData, At(3), d => d.DefaultFillerMode);

        result.ShouldBe(PlayoutDeco);
    }

    [Test]
    public void GetDecoFor_Should_Skip_Later_Item_Listed_First()
    {
        var afternoon = new Deco { Id = 1, DefaultFillerMode = DecoMode.Override };
        var morning = new Deco { Id = 2, DefaultFillerMode = DecoMode.Override };
        PlayoutReferenceData referenceData = ReferenceData(Item(afternoon, 12, 18), Item(morning, 6, 12));

        Option<Deco> result = BlockPlayoutFillerBuilder.GetDecoFor(referenceData, At(9), d => d.DefaultFillerMode);

        result.ShouldBe(morning);
    }

    [Test]
    public void GetDecoFor_Should_Select_Item_Ending_At_Midnight()
    {
        var evening = new Deco { Id = 1, DefaultFillerMode = DecoMode.Override };
        PlayoutReferenceData referenceData = ReferenceData(Item(evening, 18, 0));

        Option<Deco> result = BlockPlayoutFillerBuilder.GetDecoFor(referenceData, At(21), d => d.DefaultFillerMode);

        result.ShouldBe(evening);
    }

    [Test]
    public void GetDecoFor_Should_Use_Requested_Mode()
    {
        var deco = new Deco
        {
            Id = 1,
            DefaultFillerMode = DecoMode.Inherit,
            BreakContentMode = DecoMode.Override
        };
        PlayoutReferenceData referenceData = ReferenceData(Item(deco, 6, 12));

        BlockPlayoutFillerBuilder.GetDecoFor(referenceData, At(9), d => d.DefaultFillerMode)
            .ShouldBe(PlayoutDeco);
        BlockPlayoutFillerBuilder.GetDecoFor(referenceData, At(9), d => d.BreakContentMode)
            .ShouldBe(deco);
    }
}
