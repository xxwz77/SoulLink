using System.Security.Cryptography;

namespace SoulLink.CoopSeat;

// Shared by the resource packer and the signed worker.
internal static class GuestScriptResources
{
    internal const string DirectoryName = "User/JsScript/ArtifactsGroupPurchasing";
    internal const string Script = "main.js";
    internal const string ScriptHash = "621516D33E3ECE5B0EB5BB93F36A92023A50345542B4E23AEF7C9EECD7138D7B";
    internal const string Recognition = "assets/RecognitionObject/";
    internal const string Targets = "assets/targetItems";

    internal static readonly IReadOnlyDictionary<string, string> Images = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["assets/MainUI.png"] = "F95D1BA04314D47F4127ACE66743DD1504874AB05B30C174A215A9C06F2C2662",
        ["assets/F_Dialogue.png"] = "CE0100EBF90A4C98E6B34B5EE3777D973C9AE05322972D552FC718817E66271B",
        ["assets/拾取滚轮.png"] = "957C6797B250334B7B56ACC0EAC3BD6A47105D7E0EC52A220E2A0D8CCE3550A6",
        [Recognition + "MainUI.png"] = "F95D1BA04314D47F4127ACE66743DD1504874AB05B30C174A215A9C06F2C2662",
        [Recognition + "leaveTeam.png"] = "3435ED849C3E8E1CD869D44D5F496A785A00AD48119502E452D98F0D978707A8",
        [Recognition + "kickButton.png"] = "52A3C74F665CB9847F69B1A0AB46CAF751B10A74296CE9E2EB621DB56114D634",
        [Recognition + "kickAll.png"] = "F1DC69393C48E7D1CD01618B7DE736CCB92F22129040B46C0061DBD6FDF0B602",
        [Recognition + "confirmKick.png"] = "E04A177688E93A68F44ECAB2C3C4F9677A706A1E15109E56B555C1CD6FC9FB50",
        [Recognition + "0P.png"] = "F8C1D87C1752D527E8E94E181F9E84D265B66AE2442E697DF67CAC6F53778C1D",
        [Recognition + "1P.png"] = "D81F1988150CB9F2183E3A582C6F382D7B4E6ED0011B83D899A8F91CD69FABE8",
        [Recognition + "2P.png"] = "DD0553471F3E5823E602474F7F7DFFDEBA8CC6FB407FAC4EA1433A130F93DCF8",
        [Recognition + "3P.png"] = "A16C7A2BA4D3E9350DBF6197C516F8B2FC4489D293899BBCA14680FFBABCA0F6",
        [Recognition + "4P.png"] = "F016E0C644AA9A8496C6B2C67142248473C2A4E0BD66225E5A0052A6E28FCF6E",
        [Recognition + "enterUID.png"] = "1E6251837160090A281B8048266F791A61847EC9486734742C78B8C1D15CC2BF",
        [Recognition + "search.png"] = "F213C053EFA94376F8C9873762C38DDEBF9F8FC0D9E1DBF4A84046B90AD4BB00",
        [Recognition + "requestEnter.png"] = "D22CFCD6A53F402FEC819D72AC13F4B6E4862A24B22130E8D36BBA7ED6E079CE",
        [Recognition + "复苏.png"] = "F011F9BB0D1FFB4654C859B03132066ED124A24DA04C10F6795B5BF87975EAB7",
        [Recognition + "readingUI.png"] = "22D9DB49A09C8AC79C129375E40D73F04DEB9E27F8AE314968E19318BC71C0B1",
        [Recognition + "dialogueUI.png"] = "B078CF900D0EFED726B7C0AADCD080A9DC6530F343281026DB548EFD185C6F6F",
        [Targets + "/沉玉仙茗.png"] = "960E7B6B4922255430E0C6CF14D286776C919303BE44E0E5B52459CB1E61243F",
        [Targets + "/调查.png"] = "17379F88A18D76E22239F7AF7433E1FCDC75584F3E4DAEFC816BA05EDC4B39D4",
        [Targets + "/风息花.png"] = "455A43E4E319949C1F8D4FBD5DA13510DDB430AC0A691B51FF668B21188B7A12",
        [Targets + "/冒险家.png"] = "E201AE7BFC6B407447E6F05657CC0AA5190DC9E940E0CCC1E993452D94BDB025",
        [Targets + "/某晶蝶.png"] = "E537C02AAB8DFF80BEF5380DC49C60D4EA507B4E3369BCFB30C3A32027429C64",
        [Targets + "/幸运儿.png"] = "4E6910D3EB6753E6BE680E8F74E2A5CCDEE5609B1DEDC7CD0B8341C707811491",
        [Targets + "/游医.png"] = "0C6916C6DF641BADABBAC1670B4CC23C995E49D5C427FB84F5300B4D678B3C17"
    };

    internal static byte[] ReadChecked(string file, string expected)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("团购资源文件过大。");
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new InvalidDataException($"团购脚本 2.8.3 资源校验失败（{Path.GetFileName(file)}）。");
        return bytes;
    }
}
