using System.Threading.Tasks;
using Registry.Web.Data.Models;
using Registry.Web.Services.ShareLinks;

namespace Registry.Web.Services.Ports;

/// <summary>
/// The link sessions of the visitors: the proof in the browser that a share link was opened. A session reads the dataset
/// of its link and nothing else; <see cref="IAuthManager"/> is the one who asks.
/// </summary>
public interface IShareLinkSessions
{
    /// <summary>
    /// The link of the session of this request, when the session still reads <paramref name="dataset"/>: the session has
    /// not ended, the link exists, is a link of this dataset, has the password it was opened with and has not ended, and
    /// the owner of the organization is active. A request without a session costs no query.
    /// </summary>
    /// <returns>The link, or null when the request has no such session.</returns>
    Task<ShareLinkSnapshot?> FindAsync(Dataset dataset);

    /// <summary>Starts the session of <paramref name="link"/> in the browser of this request (a cookie).</summary>
    /// <param name="link">The link that was opened, with its dataset and the organization of that.</param>
    void Start(DatasetShareLink link);
}
