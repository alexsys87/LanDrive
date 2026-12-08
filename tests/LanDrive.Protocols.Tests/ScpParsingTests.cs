using LanDrive.Protocols;

namespace LanDrive.Protocols.Tests;

public class ScpParsingTests
{
    [Fact]
    public void ParsesFindOutput()
    {
        string output = "d\t4096\t1700000000.5\tdocs\0f\t12\t1700000001.0000000000\tfile with\ttab.txt\0" +
                        "c\t0\t1700000000\tnull-device\0N\t9\t1700000000\tbroken-link\0";
        var items = ScpFileSystem.ParseFind(output);
        Assert.Equal(3, items.Count);
        Assert.True(items[0].IsDirectory);
        Assert.Equal(0L, items[0].Length);
        Assert.Equal("file with\ttab.txt", items[1].Name);
        Assert.Equal(12L, items[1].Length);
        Assert.Equal(new DateTime(2023, 11, 14, 22, 13, 21, DateTimeKind.Utc), items[1].LastWriteTimeUtc);
        Assert.Equal("broken-link", items[2].Name);
    }

    [Fact]
    public void ParsesStatOutput()
    {
        string output = "directory|4096|1700000000|sub\nregular file|5|1700000000|a|b.txt\nregular empty file|0|1700000000|e\nsocket|0|0|s\n";
        var items = ScpFileSystem.ParseStat(output);
        Assert.Equal(3, items.Count);
        Assert.Equal("a|b.txt", items[1].Name);
        Assert.Equal(0L, items[2].Length);
    }

    [Fact]
    public void ParsesDf()
    {
        var space = ScpFileSystem.ParseDf("Filesystem     1024-blocks      Used Available Capacity Mounted on\n/dev/sda1 my disk  1000  400  600  40% /\n");
        Assert.NotNull(space);
        Assert.Equal(1000L * 1024, space!.TotalBytes);
        Assert.Equal(600L * 1024, space.FreeBytes);
    }

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it'\\''s'")]
    [InlineData("$(rm -rf /)", "'$(rm -rf /)'")]
    public void QuotesForTheShell(string value, string expected) => Assert.Equal(expected, ScpFileSystem.Quote(value));

    [Theory]
    [InlineData("", "/home/u", "/home/u")]
    [InlineData("~", "/home/u", "/home/u")]
    [InlineData("~/data", "/home/u", "/home/u/data")]
    [InlineData("/srv", "/home/u", "/srv")]
    [InlineData("C:\\share", "/", "/C:/share")]
    public void ResolvesRoot(string configured, string home, string expected) => Assert.Equal(expected, SftpFileSystem.ResolveRoot(configured, home));
}
