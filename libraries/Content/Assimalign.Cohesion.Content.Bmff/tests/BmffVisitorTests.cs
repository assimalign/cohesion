using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Content.Binary;

namespace Assimalign.Cohesion.Content.Bmff.Tests;

/// <summary>
/// Checks both visitor entry points on public, internal and profile boxes.
/// </summary>
public class BmffVisitorTests
{
    /// <summary>
    /// Gets every default registration, including models whose payload parsers are deferred.
    /// </summary>
    public static TheoryData<string> RegisteredBoxes
    {
        get
        {
            var cases = new TheoryData<string>();
            foreach (var type in BmffBoxRegistry.CreateBuilder().Factories.Keys)
            {
                cases.Add(type.ToFourCC().ToString());
            }
            return cases;
        }
    }

    /// <summary>
    /// Checks that only the internal relocation models use the fallback among registered boxes.
    /// </summary>
    /// <param name="fourCC">The registered box code.</param>
    [Theory(DisplayName = "Cohesion Test [Content.Bmff] - Accept dispatches every public registered model to its typed overload")]
    [MemberData(nameof(RegisteredBoxes))]
    public void Accept_RegisteredBox_UsesTypedOverloadUnlessInternal(string fourCC)
    {
        // Construct the model directly so deferred parsers do not substitute UnknownBox.
        var header = BmffBoxHeader.Create(FourCC.Parse(fourCC).ToBmffBoxType(), 0);
        var box = BmffBoxRegistry.Default.Create(header).ShouldNotBeNull();

        CheckDispatch(box, typed: fourCC is not ("sidx" or "saio"));
    }

    /// <summary>
    /// Checks the two public models selected by context or preservation outside the registry.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Content.Bmff] - Accept dispatches track references and preserved boxes by model")]
    public void Accept_ContextualAndPreservedBoxes_UsesTypedOverloads()
    {
        var reference = TrackReferenceTypeBox.Create(FourCC.Parse("hint"));
        var preserved = BmffModelFixtures.Opaque("sidx", []);

        CheckDispatch(reference, typed: true);
        CheckDispatch(preserved, typed: true);
    }

    /// <summary>
    /// Checks profile dispatch even when a profile replaces a built-in registration.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Content.Bmff] - Accept uses the fallback for profile boxes with built-in codes")]
    public void Accept_ProfileBoxes_UsesFallback()
    {
        var container = new ProfileContainer(BmffBoxHeader.Create(BmffBoxType.Movie, 0));
        var full = new ProfileBox(BmffBoxHeader.Create(BmffBoxType.MovieHeader, 4));
        var lazy = new LazyProfileBox();

        CheckDispatch(container, typed: false);
        CheckDispatch(full, typed: false);
        CheckDispatch(lazy, typed: false);
    }

    private static void CheckDispatch(BmffBox box, bool typed)
    {
        // Arrange
        var returning = new ResultVisitor();
        var recording = new RecordingVisitor();

        // Act
        var result = box.Accept(returning);
        box.Accept(recording);

        // Assert
        result.ShouldBe((box, typed));
        recording.Visits.ShouldBe(new[] { (box, typed) });
    }

    private sealed class ResultVisitor : BmffBoxVisitor<(BmffBox Box, bool Typed)>
    {
        // Intercept the fallback before it reaches the default shared by the typed overloads.
        public override (BmffBox, bool) Visit(BmffBox box) => (box, false);
        protected override (BmffBox, bool) VisitDefault(BmffBox box) => (box, true);
    }

    private sealed class RecordingVisitor : IBmffBoxVisitor
    {
        public List<(BmffBox Box, bool Typed)> Visits { get; } = new();

        public void Visit(BmffBox box) => Visits.Add((box, false));
        public void Visit(AdditionalMetaBox box) => Visits.Add((box, true));
        public void Visit(BinaryXmlBox box) => Visits.Add((box, true));
        public void Visit(ChunkOffset64BitBox box) => Visits.Add((box, true));
        public void Visit(ChunkOffsetBox box) => Visits.Add((box, true));
        public void Visit(CompactSampleSizeBox box) => Visits.Add((box, true));
        public void Visit(CopyrightBox box) => Visits.Add((box, true));
        public void Visit(DataEntryUrlBox box) => Visits.Add((box, true));
        public void Visit(DataEntryUrnBox box) => Visits.Add((box, true));
        public void Visit(DataInfoBox box) => Visits.Add((box, true));
        public void Visit(DataReferenceBox box) => Visits.Add((box, true));
        public void Visit(DisposableSampleBox box) => Visits.Add((box, true));
        public void Visit(EditBox box) => Visits.Add((box, true));
        public void Visit(EditListBox box) => Visits.Add((box, true));
        public void Visit(FecReservoirBox box) => Visits.Add((box, true));
        public void Visit(FileDeliveryItemInfoBox box) => Visits.Add((box, true));
        public void Visit(FileDeliverySessionGroupBox box) => Visits.Add((box, true));
        public void Visit(FilePartitionBox box) => Visits.Add((box, true));
        public void Visit(FileTypeBox box) => Visits.Add((box, true));
        public void Visit(FreeSpaceBox box) => Visits.Add((box, true));
        public void Visit(GroupIdToNameBox box) => Visits.Add((box, true));
        public void Visit(HandlerBox box) => Visits.Add((box, true));
        public void Visit(HintMediaHeaderBox box) => Visits.Add((box, true));
        public void Visit(IpmpControlBox box) => Visits.Add((box, true));
        public void Visit(IpmpInfoBox box) => Visits.Add((box, true));
        public void Visit(ItemInfoBox box) => Visits.Add((box, true));
        public void Visit(ItemInfoEntryBox box) => Visits.Add((box, true));
        public void Visit(ItemLocationBox box) => Visits.Add((box, true));
        public void Visit(ItemProtectionBox box) => Visits.Add((box, true));
        public void Visit(MediaBox box) => Visits.Add((box, true));
        public void Visit(MediaDataBox box) => Visits.Add((box, true));
        public void Visit(MediaHeaderBox box) => Visits.Add((box, true));
        public void Visit(MediaInfoBox box) => Visits.Add((box, true));
        public void Visit(MetaBox box) => Visits.Add((box, true));
        public void Visit(MetaRelationshipBox box) => Visits.Add((box, true));
        public void Visit(MovieBox box) => Visits.Add((box, true));
        public void Visit(MovieExtensionBox box) => Visits.Add((box, true));
        public void Visit(MovieExtensionHeaderBox box) => Visits.Add((box, true));
        public void Visit(MovieFragmentBox box) => Visits.Add((box, true));
        public void Visit(MovieFragmentHeaderBox box) => Visits.Add((box, true));
        public void Visit(MovieFragmentRandomAccessBox box) => Visits.Add((box, true));
        public void Visit(MovieFragmentRandomAccessOffsetBox box) => Visits.Add((box, true));
        public void Visit(MovieHeaderBox box) => Visits.Add((box, true));
        public void Visit(NullMediaHeaderBox box) => Visits.Add((box, true));
        public void Visit(OriginalFormatBox box) => Visits.Add((box, true));
        public void Visit(PartitionEntryBox box) => Visits.Add((box, true));
        public void Visit(PrimaryItemReferenceBox box) => Visits.Add((box, true));
        public void Visit(ProgressiveDownloadInfoBox box) => Visits.Add((box, true));
        public void Visit(ProtectionSchemeInfoBox box) => Visits.Add((box, true));
        public void Visit(SampleCompositionTimeBox box) => Visits.Add((box, true));
        public void Visit(SampleDecodingTimeBox box) => Visits.Add((box, true));
        public void Visit(SampleDegradationPriorityBox box) => Visits.Add((box, true));
        public void Visit(SampleDescriptionBox box) => Visits.Add((box, true));
        public void Visit(SampleGroupDescriptionBox box) => Visits.Add((box, true));
        public void Visit(SamplePaddingBitsBox box) => Visits.Add((box, true));
        public void Visit(SampleSizeBox box) => Visits.Add((box, true));
        public void Visit(SampleSubInfoBox box) => Visits.Add((box, true));
        public void Visit(SampleTableBox box) => Visits.Add((box, true));
        public void Visit(SampleToChunkBox box) => Visits.Add((box, true));
        public void Visit(SampleToGroupBox box) => Visits.Add((box, true));
        public void Visit(SchemeInformationBox box) => Visits.Add((box, true));
        public void Visit(SchemeTypeBox box) => Visits.Add((box, true));
        public void Visit(ShadowSyncSampleTableBox box) => Visits.Add((box, true));
        public void Visit(SkipBox box) => Visits.Add((box, true));
        public void Visit(SoundMediaHeaderBox box) => Visits.Add((box, true));
        public void Visit(SyncSampleTableBox box) => Visits.Add((box, true));
        public void Visit(TrackBox box) => Visits.Add((box, true));
        public void Visit(TrackExtensionBox box) => Visits.Add((box, true));
        public void Visit(TrackFragmentBox box) => Visits.Add((box, true));
        public void Visit(TrackFragmentDecodeTimeBox box) => Visits.Add((box, true));
        public void Visit(TrackFragmentHeaderBox box) => Visits.Add((box, true));
        public void Visit(TrackFragmentRandomAccessBox box) => Visits.Add((box, true));
        public void Visit(TrackFragmentRunBox box) => Visits.Add((box, true));
        public void Visit(TrackHeaderBox box) => Visits.Add((box, true));
        public void Visit(TrackReferenceBox box) => Visits.Add((box, true));
        public void Visit(TrackReferenceTypeBox box) => Visits.Add((box, true));
        public void Visit(TrackSelectionBox box) => Visits.Add((box, true));
        public void Visit(UnknownBox box) => Visits.Add((box, true));
        public void Visit(UserDataBox box) => Visits.Add((box, true));
        public void Visit(VideoMediaHeaderBox box) => Visits.Add((box, true));
        public void Visit(XmlBox box) => Visits.Add((box, true));
    }
}
