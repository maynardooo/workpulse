using System.IO.Pipes;
using WorkPulse.Service.IPC;
using Xunit;

namespace WorkPulse.Service.Tests;

/// <summary>
/// Pengujian <see cref="AgentPipeServer.BuildPipeAccessRules"/> — kebijakan
/// keamanan pipe yang dipasang saat pembuatan pipe.
///
/// Regresi Dell 24 Des 2026: pipe dibuat dengan ACL default (SYSTEM +
/// Administrators FullControl, Everyone/Anonymous Read) karena jalur P/Invoke
/// CreateNamedPipe berada di balik direktif prakondisi WINDOWS — dan simbol WINDOWS hanya
/// didefinisikan bila properti MSBuild OS adalah Windows_NT. Build di viculus
/// (Linux) tidak pernah mengompilasi jalur itu meski target -r win-x64, sehingga
/// pipe tidak pernah punya ACE untuk SID user dan Agent selalu ditolak
/// "Access to the path is denied". Perbaikan memakai API .NET
/// (NamedPipeServerStreamAcl.Create) yang tidak bergantung pada simbol kompilasi;
/// test ini mengunci isi kebijakannya agar regresi itu tidak terulang diam-diam.
/// Test ini hanya memeriksa data murni (string SID + enum hak), jadi jalan di Linux.
/// </summary>
public sealed class AgentPipeServerTests
{
    // SID user Dell (dari insiden 24 Des 2026 — pipe ditolak untuk SID ini).
    private const string DellUserSid = "S-1-5-21-2052957248-3151081838-3901093504-1001";

    // PipeAccessRights dianotasi Windows-only oleh analyzer, padahal di sini hanya
    // dipakai sebagai nilai enum di memori (tanpa panggilan API ACL) — aman di Linux.
#pragma warning disable CA1416

    [Fact]
    public void BuildPipeAccessRules_HasExactlyThreeAllowEntries()
    {
        var rules = AgentPipeServer.BuildPipeAccessRules(DellUserSid);

        Assert.Equal(3, rules.Count);

        Assert.Equal("S-1-5-18", rules[0].Sid);
        Assert.Equal(PipeAccessRights.FullControl, rules[0].Rights);

        Assert.Equal("S-1-5-32-544", rules[1].Sid);
        Assert.Equal(PipeAccessRights.FullControl, rules[1].Rights);

        Assert.Equal(DellUserSid, rules[2].Sid);
        Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, rules[2].Rights);
    }

    [Fact]
    public void BuildPipeAccessRules_HasNoEveryoneOrAnonymousEntry()
    {
        var rules = AgentPipeServer.BuildPipeAccessRules(DellUserSid);
        var sids = rules.Select(rule => rule.Sid).ToList();

        // S-1-1-0 (Everyone) dan S-1-5-7 (Anonymous) adalah ciri ACL default
        // yang menolak Agent; keduanya tidak boleh ada di pipe ini.
        Assert.DoesNotContain("S-1-1-0", sids);
        Assert.DoesNotContain("S-1-5-7", sids);
    }

    [Fact]
    public void BuildPipeAccessRules_UserSidComesFromArgument()
    {
        const string otherSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";

        var rules = AgentPipeServer.BuildPipeAccessRules(otherSid);

        Assert.Equal(otherSid, rules[2].Sid);
        Assert.Equal(PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, rules[2].Rights);
    }

#pragma warning restore CA1416
}
