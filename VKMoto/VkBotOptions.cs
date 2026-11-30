public class VkBotOptions
{
    public string Token { get; set; } = string.Empty;
    public ulong GroupId { get; set; }
    public long[] AllowedUsers { get; set; } = Array.Empty<long>();
}

