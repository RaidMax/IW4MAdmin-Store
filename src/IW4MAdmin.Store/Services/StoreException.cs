namespace IW4MAdmin.Store.Services;

/// <summary>A problem the person using the site can fix; the message is shown to them as is.</summary>
public class StoreException(string message) : Exception(message);
