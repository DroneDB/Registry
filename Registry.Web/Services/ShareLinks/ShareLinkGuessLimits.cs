using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Registry.Web.Exceptions;
using Registry.Web.Services.Users;

namespace Registry.Web.Services.ShareLinks;

/// <summary>
/// The limits on guessing the password of a share link (singleton): the attempts of the client address, which are those
/// of every password of the Registry (<see cref="SignInThrottle"/>), and the incorrect passwords of each link from all
/// addresses together, in a fixed hour. Only incorrect passwords count. An attempt of a link is reserved before its
/// password is verified, so guesses sent together cannot pass the limit together; a correct password gives it back.
/// Open sessions are not touched.
/// </summary>
public sealed class ShareLinkGuessLimits
{
    /// <summary>The incorrect passwords one link takes in one window.</summary>
    public const int IncorrectPerLink = 50;

    /// <summary>The window of <see cref="IncorrectPerLink"/>, from its first incorrect password.</summary>
    public static readonly TimeSpan LinkWindow = TimeSpan.FromHours(1);

    private readonly SignInThrottle _addresses;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Window> _links = [];

    // The attempts of one link since Start
    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; } = start;
        public int Count { get; set; }
    }

    public ShareLinkGuessLimits(SignInThrottle addresses, TimeProvider time)
    {
        _addresses = addresses;
        _time = time;
    }

    /// <summary>One attempt at the password of a link, to be told how it went.</summary>
    public sealed class Guess
    {
        private readonly ShareLinkGuessLimits _limits;
        private readonly HttpContext _context;
        private readonly Guid _linkId;
        private readonly object _window;

        internal Guess(ShareLinkGuessLimits limits, HttpContext context, Guid linkId, object window)
        {
            _limits = limits;
            _context = context;
            _linkId = linkId;
            _window = window;
        }

        /// <summary>The password was correct: the attempt does not count.</summary>
        public void Correct() => _limits.GiveBack(_linkId, _window);

        /// <summary>The password was not correct: it counts for the link (reserved) and for the address.</summary>
        /// <exception cref="TooManyRequestsException">The address used up its attempts while the password was verified.</exception>
        public void Incorrect() =>
            _limits._addresses.CountAttempt(_context, TooManyRequestsException.IncorrectLinkPasswords);
    }

    /// <summary>Takes one attempt at the password of <paramref name="linkId"/>, before the password is verified.</summary>
    /// <returns>The attempt.</returns>
    /// <exception cref="TooManyRequestsException">A limit is reached.</exception>
    public Guess Begin(HttpContext context, Guid linkId)
    {
        _addresses.EnsureAllowed(context, TooManyRequestsException.IncorrectLinkPasswords);

        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_links.TryGetValue(linkId, out var window) || now - window.Start >= LinkWindow)
                _links[linkId] = window = new Window(now);

            if (window.Count >= IncorrectPerLink)
                throw TooManyRequestsException.IncorrectLinkPasswords(
                    Math.Max(1, (int)Math.Ceiling((window.Start + LinkWindow - now).TotalSeconds)));

            window.Count++;
            return new Guess(this, context, linkId, window);
        }
    }

    // A window that has been replaced keeps its own count: nothing of the current one is given back
    private void GiveBack(Guid linkId, object window)
    {
        lock (_gate)
        {
            // No incorrect password left in it: the hour starts with the next one
            if (_links.TryGetValue(linkId, out var current) && ReferenceEquals(current, window) && --current.Count == 0)
                _links.Remove(linkId);
        }
    }
}
