namespace Gdex;

/// <summary>An error worth showing the user as a plain message, without a stack trace.</summary>
public sealed class GdexException(string message) : Exception(message);
