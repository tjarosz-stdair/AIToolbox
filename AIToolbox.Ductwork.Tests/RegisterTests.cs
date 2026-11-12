using AIToolbox.Ductwork.Contracts;
using AIToolbox.Ductwork.Core.Counting;

namespace AIToolbox.Ductwork.Tests;

public class RegisterTests
{
    private static long _id = 5000;

    private static EntityRecord Boot(string size = "12x10x7", long? buildingType = 1, ReviewStatus review = ReviewStatus.Proposed, Disposition disposition = Disposition.Included, decimal qty = 1) => new()
    {
        EntityId = Interlocked.Increment(ref _id), JobId = 1, DetectionId = "d" + _id, Type = "Boot", Size = size, Quantity = qty, BuildingTypeId = buildingType,
        ReviewStatus = review, Disposition = disposition, Box = new BoundingBox(10, 20, 30, 40), SheetViewRef = "M1.2", SheetViewId = 9
    };

    private static EntityRecord Register(EntityRecord boot, bool follows = true, string? size = null, decimal qty = 1, Disposition disposition = Disposition.Included) => new()
    {
        EntityId = Interlocked.Increment(ref _id), JobId = 1, DetectionId = "r" + _id, Type = "Grille", Size = size, Model = "White louvered", Quantity = qty,
        ParentEntityId = boot.EntityId, SizeFollowsParent = follows, ReviewStatus = ReviewStatus.Manual, Disposition = disposition
    };

    [Theory]
    [InlineData("12x10x7", "12x10")]
    [InlineData("4x10x7", "4x10")]
    [InlineData(" 12 X 10 X 7 ", "12x10")]
    [InlineData("4x10", "4x10")]                    // two dimensions: kept whole
    [InlineData("14x9 Pass Through", "14x9 Pass Through")]
    [InlineData("8", "8")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_face_of_a_boot_is_its_first_two_dimensions(string? size, string? face) => Assert.Equal(face, RegisterResolver.BootFace(size));

    [Fact]
    public void A_register_takes_its_boots_place_building_types_and_size_face()
    {
        var boot = Boot();
        var reg = Register(boot);
        var list = RegisterResolver.Effective([boot, reg]);
        var e = list.Single(x => x.EntityId == reg.EntityId);

        Assert.Equal(("12x10", (long?)1, "M1.2", 9L), (e.Size, e.BuildingTypeId, e.SheetViewRef, e.SheetViewId));
        Assert.Equal(boot.Box, e.Box);
        Assert.Equal("Grille", e.Type);                      // its own
        Assert.Same(boot, list.Single(x => x.EntityId == boot.EntityId));
    }

    [Fact]
    public void A_register_with_its_own_size_keeps_it_and_its_quantity_is_per_boot()
    {
        var boot = Boot(qty: 3);
        var own = Register(boot, follows: false, size: "14x8", qty: 2);
        var e = RegisterResolver.Effective([boot, own]).Single(x => x.EntityId == own.EntityId);
        Assert.Equal(("14x8", 6m), (e.Size, e.Quantity));    // 2 per boot x 3 boots
    }

    [Fact]
    public void A_register_follows_when_its_boot_is_rejected_excluded_or_to_be_decided()
    {
        var rejected = Boot(review: ReviewStatus.Rejected);
        Assert.Equal(ReviewStatus.Rejected, RegisterResolver.Effective([rejected, Register(rejected)]).Last().ReviewStatus);

        var excluded = Boot(disposition: Disposition.Excluded);
        var e = RegisterResolver.Effective([excluded, Register(excluded)]).Last();
        Assert.Equal((Disposition.Excluded, "Its boot is Excluded."), (e.Disposition, e.DispositionReason));

        var tbd = Boot(disposition: Disposition.TBD);
        Assert.Equal(Disposition.TBD, RegisterResolver.Effective([tbd, Register(tbd)]).Last().Disposition);

        // A register of its own that is already set aside stays as it is.
        var factory = Boot();
        var set = Register(factory, disposition: Disposition.FactoryFurnished);
        Assert.Equal(Disposition.FactoryFurnished, RegisterResolver.Effective([factory, set]).Last().Disposition);
    }

    [Fact]
    public void The_boots_of_a_page_are_found_when_a_register_is_listed_without_them()
    {
        var boot = Boot();
        var reg = Register(boot);
        Assert.Equal([boot.EntityId], RegisterResolver.MissingParents([reg]));
        Assert.Empty(RegisterResolver.MissingParents([boot, reg]));
        Assert.Equal("12x10", RegisterResolver.Effective([reg], [boot]).Single().Size);
    }

    [Fact]
    public void Registers_are_counted_in_the_boots_building_type_with_the_multiplier_and_not_when_the_boot_is_rejected()
    {
        var type = new BuildingTypeRecord { BuildingTypeId = 1, JobId = 1, Name = "Capewood", Kind = BuildingKind.UnitType, Multiplier = 4, MultiplierSource = MultiplierSource.Manual, Confirmed = true, CreatedBy = "t" };
        var b1 = Boot("12x10x7");
        var b2 = Boot("12x10x7");
        var b3 = Boot("8x6x5", review: ReviewStatus.Rejected);
        var items = RegisterResolver.Effective([b1, b2, b3, Register(b1), Register(b2), Register(b3)]);

        var sheet = CountSheetBuilder.Build(1, [type], items);
        var grille = sheet.Totals.Single(t => t.Type == "Grille");
        Assert.Equal(("12x10", 8m), (grille.Size, grille.Total));          // 2 registers x 4 buildings; the rejected boot's register is not counted
    }
}
