namespace DocumentControl.Application.Interfaces;
using DocumentControl.Application.Common;

/// <summary>
/// Validates and normalizes user-supplied file paths.
/// Implementation is injectable — no static state.
/// </summary>
public interface IPathValidator
{
    /// <summary>
    /// Validates, normalizes and whitelist-checks a raw user path.
    /// </summary>
    /// <returns>
    /// Success with normalized absolute path, or Failure with error message.
    /// </returns>
    Result<string> Validate(string rawPath);
}
