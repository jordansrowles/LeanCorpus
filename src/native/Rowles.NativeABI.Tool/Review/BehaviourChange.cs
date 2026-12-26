namespace Rowles.NativeABI.Tool.Review;

public sealed record BehaviourChange(string Kind, string Method, string[] Exports)
{
    public override string ToString()
    {
        var direct = Exports.Where(e => !e.StartsWith('?')).ToArray();
        var possible = Exports.Where(e => e.StartsWith('?')).Select(e => e.Substring(1)).Except(direct).ToArray();
        return $"{Kind} {Method}" + (direct.Length == 0 ? "" : " affects " + string.Join(", ", direct))
            + (possible.Length == 0 ? "" : " may affect via dispatch " + string.Join(", ", possible));
    }
}
