namespace XppVsCode.Server.ElementTypes
{
    /// <summary>
    /// The form pattern engine (required controls from Microsoft's pattern definitions, values from PatternAnalyzer):
    /// body and result JSON as <c>xpp_apply_form_pattern</c>. Implemented by the metadata bridge and passed to the form
    /// handler by the composition root.
    /// </summary>
    public interface IFormPatternApplier
    {
        string ApplyFormPatternJson(string body);
    }
}
