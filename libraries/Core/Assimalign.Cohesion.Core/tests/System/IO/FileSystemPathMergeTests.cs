using System;

using Shouldly;

using Xunit;

namespace System.IO.Tests;

/// <summary>
/// Verifies that <see cref="FileSystemPath.Merge"/> matches whole segments and preserves the
/// path root even when parent segments lead outside the starting directory.
/// </summary>
public class FileSystemPathMergeTests
{
    /// <summary>
    /// Verifies that a shared prefix ending inside a segment cannot match a rooted path.
    /// </summary>
    /// <param name="left">The base path.</param>
    /// <param name="right">A rooted path outside the base.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: a rooted path that only shares text with the left path should not merge")]
    [InlineData("/srv/public", "/srv/public2/secret.txt")]
    [InlineData("/srv/public", "/srv/publicity")]
    [InlineData("C:/srv/public", "C:/srv/public2/secret.txt")]
    [InlineData("//server/share", "//server/share2/secret.txt")]
    public void Merge_RootedSiblingPrefix_ShouldThrow(string left, string right)
    {
        // Arrange
        FileSystemPath leftPath = FileSystemPath.Parse(left);
        FileSystemPath rightPath = FileSystemPath.Parse(right);

        // Act
        Func<FileSystemPath> merge = () => leftPath.Merge(rightPath);

        // Assert
        Should.Throw<ArgumentException>(() => merge());
    }

    /// <summary>
    /// Verifies that a rooted path matching the base on a segment boundary is returned unchanged.
    /// </summary>
    /// <param name="left">The base path.</param>
    /// <param name="right">The base path or a descendant.</param>
    /// <param name="expected">The expected path text.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: a rooted path under the left path on a segment boundary should be returned")]
    [InlineData("/srv/public", "/srv/public/index.html", "/srv/public/index.html")]
    [InlineData("/srv/public", "/srv/public", "/srv/public")]
    [InlineData("/", "/etc/hosts", "/etc/hosts")]
    [InlineData("C:/", "C:/data/file.txt", "C:/data/file.txt")]
    [InlineData("C:/srv/public", "C:/srv/public/css/site.css", "C:/srv/public/css/site.css")]
    [InlineData("//server/share", "//server/share/file.txt", "//server/share/file.txt")]
    public void Merge_RootedPathUnderLeft_ShouldReturnRightPath(string left, string right, string expected)
    {
        // Arrange
        FileSystemPath leftPath = FileSystemPath.Parse(left);
        FileSystemPath rightPath = FileSystemPath.Parse(right);

        // Act
        FileSystemPath merged = leftPath.Merge(rightPath);

        // Assert
        merged.ToString().ShouldBe(expected);
    }

    /// <summary>
    /// Verifies that a relative path is joined unless the base matches whole segments.
    /// </summary>
    /// <param name="left">The relative base path.</param>
    /// <param name="right">The relative path to merge.</param>
    /// <param name="expected">The expected merged path.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: a relative path that only shares text with the left path should be joined")]
    [InlineData("users", "users/johndoe", "users/johndoe")]
    [InlineData("users", "usersx/johndoe", "users/usersx/johndoe")]
    public void Merge_RelativePrefix_ShouldMatchOnSegmentBoundary(string left, string right, string expected)
    {
        // Arrange
        FileSystemPath leftPath = FileSystemPath.Parse(left);
        FileSystemPath rightPath = FileSystemPath.Parse(right);

        // Act
        FileSystemPath merged = leftPath.Merge(rightPath);

        // Assert
        merged.ToString().ShouldBe(expected);
    }

    /// <summary>
    /// Verifies that ignoring case is opt-in and preserves the input spelling.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: the prefix match should honor ignoreCase")]
    public void Merge_DifferentlyCasedPrefix_ShouldMatchOnlyWhenIgnoringCase()
    {
        // Arrange
        FileSystemPath left = FileSystemPath.Parse("/srv/public");
        FileSystemPath right = FileSystemPath.Parse("/SRV/PUBLIC/index.html");

        // Act
        FileSystemPath merged = left.Merge(right, ignoreCase: true);

        // Assert
        merged.ToString().ShouldBe("/SRV/PUBLIC/index.html");
        Should.Throw<ArgumentException>(() => left.Merge(right));
        Should.Throw<ArgumentException>(() => left.Merge(right, ignoreCase: false));
    }

    /// <summary>
    /// Verifies that ordinal matching distinguishes equal-length segments whose soft hyphens
    /// occur at different positions, even though linguistic comparisons can skip them.
    /// </summary>
    /// <param name="ignoreCase">Whether to ignore case in the prefix comparison.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: soft hyphens should count in both ordinal comparisons")]
    [InlineData(false)]
    [InlineData(true)]
    public void Merge_DifferentSoftHyphenPositions_ShouldThrow(bool ignoreCase)
    {
        // Arrange
        FileSystemPath left = FileSystemPath.Parse("/srv/pu\u00ADblic");
        FileSystemPath right = FileSystemPath.Parse("/srv/pub\u00ADlic/index.html");

        // Act / Assert
        Should.Throw<ArgumentException>(() => left.Merge(right, ignoreCase));
    }

    /// <summary>
    /// Verifies that each leading parent segment removes one directory and preserves the root.
    /// </summary>
    /// <param name="left">The base path.</param>
    /// <param name="right">The path beginning with parent segments.</param>
    /// <param name="expected">The expected path after navigation.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: parent segments should navigate up and keep the path root")]
    [InlineData("/srv/public/css", "../img/logo.png", "/srv/public/img/logo.png")]
    [InlineData("/srv/public", "../secret.txt", "/srv/secret.txt")]
    [InlineData("/srv/public", "../../etc/hosts", "/etc/hosts")]
    [InlineData("/srv/public", "..", "/srv")]
    [InlineData("C:/srv/public", "../../file.txt", "C:/file.txt")]
    [InlineData("//server/share/dir", "../file.txt", "//server/share/file.txt")]
    [InlineData("users/path1/path2", "../../johndoe", "users/johndoe")]
    [InlineData("users", "../file.txt", "file.txt")]
    public void Merge_ParentSegments_ShouldNavigateWithinThePathRoot(string left, string right, string expected)
    {
        // Arrange
        FileSystemPath leftPath = FileSystemPath.Parse(left);
        FileSystemPath rightPath = FileSystemPath.Parse(right);

        // Act
        FileSystemPath merged = leftPath.Merge(rightPath);

        // Assert
        merged.ToString().ShouldBe(expected);
    }

    /// <summary>
    /// Verifies that navigation fails when a parent segment would cross the root.
    /// </summary>
    /// <param name="left">The base path.</param>
    /// <param name="right">The path with too many parent segments.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: parent segments that climb above the path root should throw")]
    [InlineData("/srv/public", "../../../file.txt")]
    [InlineData("/", "../file.txt")]
    [InlineData("C:/srv/public", "../../../file.txt")]
    [InlineData("//server/share/dir", "../../file.txt")]
    [InlineData("users", "../../file.txt")]
    public void Merge_ParentSegmentsAboveRoot_ShouldThrow(string left, string right)
    {
        // Arrange
        FileSystemPath leftPath = FileSystemPath.Parse(left);
        FileSystemPath rightPath = FileSystemPath.Parse(right);

        // Act
        Func<FileSystemPath> merge = () => leftPath.Merge(rightPath);

        // Assert
        Should.Throw<ArgumentException>(() => merge());
    }

    /// <summary>
    /// Verifies that two leading dots in a longer name do not trigger parent navigation.
    /// </summary>
    /// <param name="left">The base path.</param>
    /// <param name="right">The path beginning with a name such as <c>..config</c>.</param>
    /// <param name="expected">The expected joined path.</param>
    [Theory(DisplayName = "Cohesion Test [Core] - FileSystemPath.Merge: a name that only begins with two dots should join as an ordinary segment")]
    [InlineData("/srv/public", "..config", "/srv/public/..config")]
    [InlineData("/", "..config/app.json", "/..config/app.json")]
    public void Merge_NameStartingWithTwoDots_ShouldJoinAsSegment(string left, string right, string expected)
    {
        // Arrange
        FileSystemPath leftPath = FileSystemPath.Parse(left);
        FileSystemPath rightPath = FileSystemPath.Parse(right);

        // Act
        FileSystemPath merged = leftPath.Merge(rightPath);

        // Assert
        merged.ToString().ShouldBe(expected);
    }
}
