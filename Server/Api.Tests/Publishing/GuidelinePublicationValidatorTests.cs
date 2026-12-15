// Copyright (c) 2025 Ekkodale GmbH. All rights reserved.
//
// This file is part of the gaeco platform system.
//
// Use of this file is governed by the terms of the license
// in LICENSE.md at the root of this repository.
// Unauthorized copying, modification, distribution, or use of this file,
// via any medium, is strictly prohibited except as expressly permitted
// under that license.

using Guideline.Model.Model;
using Gaeco.Guideline.Api.Services.Publishing;
using Gaeco.Guideline.Api.Validation;
using Xunit;

namespace Gaeco.Guideline.Api.Tests.Publishing;

public class GuidelinePublicationValidatorTests
{
    [Fact]
    public void Validate_WithPublishableGuideline_ReturnsNoErrors()
    {
        Assert.Empty(GuidelinePublicationValidator.Validate(Guid.Empty, new TestGuidelines().Guideline).Errors);
    }

    [Fact]
    public void Validate_WithReferencedOnlyClassificationReusingAnIdentifier_ReportsIt()
    {
        // The structure validator only sees the classifications the domain lists.
        var test = new TestGuidelines();
        test.WallStandardClass.Identifier = TestGuidelines.Slab;

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Contains(errors, e => e.Code == GuidelineIssueCodes.DuplicateClassification && e.Classification == TestGuidelines.Slab && e.Message.Contains("not unique"));
    }

    [Fact]
    public void Validate_WithClassificationAboveMessageLimit_ReportsIt()
    {
        var test = new TestGuidelines();
        test.Height.Description = new string('x', 64 * 1024);
        for (var i = 0; i < 20; i++)
        {
            test.SlabClass.ClassificationProperties.Add(new ClassificationProperty
            {
                Identifier = $"urn:test:cp:Height{i}",
                PropertyAssignment = new PropertySimpleAssignment { Property = test.Height },
            });
        }

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Contains(errors, e => e.Code == GuidelineIssueCodes.ClassificationTooLarge && e.Classification == TestGuidelines.Slab && e.Message.Contains("too large"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Validate_AtAndOverTheEventLimit_LeavesRoomForKeyAndHeaders(int overLimit, bool reported)
    {
        var test = new TestGuidelines();
        test.SlabClass.Description = "x";
        var padding = GuidelinePublicationValidator.MaxEventBytes - SizeOfSlab(test) + overLimit;
        test.SlabClass.Description = new string('x', 1 + (int)padding);
        Assert.Equal(GuidelinePublicationValidator.MaxEventBytes + overLimit, SizeOfSlab(test));

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Equal(reported, errors.Any(e => e.Code == GuidelineIssueCodes.ClassificationTooLarge && e.Classification == TestGuidelines.Slab));
    }

    [Fact]
    public void Validate_WithAHeaderAboveTheEventLimit_ReportsIt()
    {
        var test = new TestGuidelines();
        test.Guideline.Domain!.Description = new string('x', GuidelinePublicationValidator.MaxEventBytes);

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, new ModelGuideline(test.Guideline)).Errors;

        Assert.Contains(errors, e => e.Code == GuidelineIssueCodes.HeaderTooLarge && e.Classification is null);
    }

    [Fact]
    public void Validate_WithANulCharacterInAClassification_ReportsIt()
    {
        var test = new TestGuidelines();
        test.SlabClass.Name = "Slab\0";

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Contains(errors, e => e.Code == GuidelineIssueCodes.NulCharacter && e.Classification == TestGuidelines.Slab);
    }

    [Fact]
    public void Validate_WithANulCharacterInTheHeader_ReportsIt()
    {
        var test = new TestGuidelines();
        test.Guideline.Domain!.Name = "Test\0domain";

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, new ModelGuideline(test.Guideline)).Errors;

        Assert.Contains(errors, e => e.Code == GuidelineIssueCodes.NulCharacter && e.Classification is null);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Validate_AtAndOverTheIdentifierLimit_CountsItsUtf8Bytes(int overLimit, bool reported)
    {
        var test = new TestGuidelines();
        test.WallHeight.Identifier = new string('ü', (GuidelinePublicationValidator.MaxIdentifierBytes + overLimit) / 2)
            + new string('x', (GuidelinePublicationValidator.MaxIdentifierBytes + overLimit) % 2);

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Equal(reported, errors.Any(e => e.Code == GuidelineIssueCodes.IdentifierTooLong && e.Classification == TestGuidelines.Wall));
    }

    [Fact]
    public void Validate_WithALongPropertyIdentifier_ReportsItForEveryClassificationThatCarriesIt()
    {
        var test = new TestGuidelines();
        test.Height.Identifier = new string('x', GuidelinePublicationValidator.MaxIdentifierBytes + 1);

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Equal(
            [TestGuidelines.Wall, TestGuidelines.Slab, TestGuidelines.WallStandard],
            errors.Where(e => e.Code == GuidelineIssueCodes.IdentifierTooLong).Select(e => e.Classification));
    }

    [Fact]
    public void Validate_WithCopiesThatDifferInListingAndEnumItems_ReturnsNoErrors()
    {
        var test = new TestGuidelines();
        test.AddCopies();

        Assert.Empty(GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors);
    }

    [Fact]
    public void Validate_WithCopiesOfAPropertyWithAnotherStorageType_ReportsItOnce()
    {
        var test = new TestGuidelines();
        test.AddCopies(height => height.StorageType = global::Guideline.Model.Enums.StorageType.Integer);

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, new ModelGuideline(test.Guideline)).Errors;

        var conflict = Assert.Single(errors, e => e.Code == GuidelineIssueCodes.ConflictingDefinition);
        Assert.Equal(TestGuidelines.Slab, conflict.Classification);
        Assert.Contains(test.Height.Identifier, conflict.Message);
        Assert.Contains(TestGuidelines.Wall, conflict.Message);
    }

    [Fact]
    public void Validate_WithCopiesOfAPropertySetWithAnotherName_ReportsIt()
    {
        var test = new TestGuidelines();
        test.SlabClass.ClassificationProperties.First().PropertySet = new PropertySet { ID = test.Common.ID, Identifier = test.Common.Identifier, Name = "Pset_Other" };

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        var conflict = Assert.Single(errors, e => e.Code == GuidelineIssueCodes.ConflictingDefinition);
        Assert.Equal(TestGuidelines.Slab, conflict.Classification);
        Assert.Contains(test.Common.Identifier, conflict.Message);
    }

    [Fact]
    public void Validate_WithALongPropertySetIdentifier_ReportsIt()
    {
        var test = new TestGuidelines();
        test.Common.Identifier = new string('x', GuidelinePublicationValidator.MaxIdentifierBytes + 1);

        var errors = GuidelinePublicationValidator.Validate(Guid.Empty, test.Guideline).Errors;

        Assert.Contains(errors, e => e.Code == GuidelineIssueCodes.IdentifierTooLong && e.Classification == TestGuidelines.Wall);
    }

    private static long SizeOfSlab(TestGuidelines test) => GuidelineEventMapper.Measure(
        GuidelineEventMapper.MapClassifications(Guid.Empty, test.Guideline).Single(c => c.Classification.Identifier == TestGuidelines.Slab)).Size;
}
