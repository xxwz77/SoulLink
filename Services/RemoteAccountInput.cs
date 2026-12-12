using System;
using System.Net.Mail;
using System.Text;

namespace SoulLink.Services;

internal static class RemoteAccountInput
{
    internal const string UsernameHint = "可用 1 或 2 个汉字，或 3–32 个字母、数字、下划线、短横线。";
    internal const string PasswordHint = "密码需为 6–128 个字符。";
    internal const string CodeHint = "请输入邮件中的 6 位数字。";
    internal const string RequestCodeHint = "请先发送验证码。";

    internal static string? UsernameError(string value)
    {
        string username = value.Trim();
        if (username.Length is >= 3 and <= 32)
        {
            bool valid = true;
            foreach (char c in username)
                if (!char.IsLetterOrDigit(c) && c is not '_' and not '-')
                {
                    valid = false;
                    break;
                }
            if (valid) return null;
        }

        int count = 0;
        foreach (Rune rune in username.EnumerateRunes())
            if (++count > 2 || !IsHan(rune)) return UsernameHint;
        return count > 0 ? null : UsernameHint;
    }

    private static bool IsHan(Rune rune) => rune.Value == 0x3007 || (Rune.IsLetter(rune) && rune.Value is
        (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or
        (>= 0x20000 and <= 0x2EE5F) or (>= 0x2F800 and <= 0x2FA1F) or (>= 0x30000 and <= 0x323AF));

    internal static string? PasswordError(string value) => value.Length is >= 6 and <= 128 ? null : PasswordHint;

    internal static string? ConfirmPasswordError(string password, string confirmation) =>
        confirmation.Length == 0 ? "请再次输入新密码。" :
        password == confirmation ? null : "两次输入的新密码不一致。";

    internal static string? EmailError(string value)
    {
        string email = value.Trim();
        if (email.Length > 254) return "邮箱地址最多 254 个字符。";
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email || address.DisplayName.Length != 0)
            return "请输入有效的邮箱地址。";
        foreach (char c in email)
            if (!char.IsAscii(c)) return "邮箱地址仅支持 ASCII 字符。";
        return null;
    }

    internal static string? CodeError(string code)
    {
        if (code.Length != 6) return CodeHint;
        foreach (char c in code)
            if (!char.IsAsciiDigit(c)) return CodeHint;
        return null;
    }
}
