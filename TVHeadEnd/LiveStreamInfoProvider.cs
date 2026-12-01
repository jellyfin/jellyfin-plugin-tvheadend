using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using TVHeadEnd.HTSP;
using TVHeadEnd.HTSP.Responses;
using TVHeadEnd.TimeoutHelper;

namespace TVHeadEnd
{
    /// <summary>
    /// Reads the elementary streams of a live TV channel from TVHeadend's service cache.
    /// </summary>
    /// <remarks>
    /// TVHeadend remembers the codec of every elementary stream it has seen on a service, so the
    /// information is available without tuning a frontend or probing the stream. It is queried
    /// through the HTSP "api" method, which needs admin rights for the configured TVHeadend user.
    /// Results are cached per channel because the codecs of a broadcast service rarely change.
    /// </remarks>
    public class LiveStreamInfoProvider
    {
        private const int MpegTsClockRate = 90000;

        private static readonly TimeSpan _cacheLifeSpan = TimeSpan.FromHours(6);
        private static readonly TimeSpan _failureLifeSpan = TimeSpan.FromMinutes(5);

        private readonly ConcurrentDictionary<string, CacheEntry> _cache = new ConcurrentDictionary<string, CacheEntry>();
        private readonly ILogger<LiveStreamInfoProvider> _logger;
        private readonly HTSConnectionHandler _htsConnectionHandler;
        private readonly TimeSpan _requestTimeout;

        /// <summary>
        /// Initializes a new instance of the <see cref="LiveStreamInfoProvider"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        /// <param name="htsConnectionHandler">The HTSP connection used for the API calls.</param>
        /// <param name="requestTimeout">How long to wait for a single API call.</param>
        public LiveStreamInfoProvider(ILogger<LiveStreamInfoProvider> logger, HTSConnectionHandler htsConnectionHandler, TimeSpan requestTimeout)
        {
            _logger = logger;
            _htsConnectionHandler = htsConnectionHandler;
            _requestTimeout = requestTimeout;
        }

        /// <summary>
        /// Gets the media streams of a channel as TVHeadend last saw them.
        /// </summary>
        /// <param name="channelId">The HTSP channel id.</param>
        /// <param name="forceDeinterlace">Whether the video stream has to be reported as interlaced.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The media streams, or <c>null</c> when TVHeadend has no usable codec information for the channel.</returns>
        public async Task<IReadOnlyList<MediaStream>?> GetMediaStreamsAsync(string channelId, bool forceDeinterlace, CancellationToken cancellationToken)
        {
            DateTime now = DateTime.UtcNow;
            if (_cache.TryGetValue(channelId, out CacheEntry? cached) && cached.Expires > now)
            {
                return Copy(cached.Streams, forceDeinterlace);
            }

            // Not cached: the channel list may simply not be loaded yet, so try again next time.
            string? channelUuid = _htsConnectionHandler.GetChannelUuid(channelId);
            if (string.IsNullOrEmpty(channelUuid))
            {
                _logger.LogInformation("[TVHclient] LiveStreamInfoProvider: no TVHeadend UUID known for channel {ChannelId}", channelId);
                return null;
            }

            IReadOnlyList<MediaStream>? streams = null;
            try
            {
                streams = await LoadMediaStreamsAsync(channelId, channelUuid, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[TVHclient] LiveStreamInfoProvider: reading the streams of channel {ChannelId} from TVHeadend failed", channelId);
            }

            _cache[channelId] = new CacheEntry(streams, now + (streams == null ? _failureLifeSpan : _cacheLifeSpan));
            return Copy(streams, forceDeinterlace);
        }

        /// <summary>
        /// Copies cached streams, because Jellyfin modifies the media streams of a source while it plans playback.
        /// </summary>
        /// <param name="streams">The cached streams.</param>
        /// <param name="forceDeinterlace">Whether to report video as interlaced 50 fps, like the plugin's other live TV paths.</param>
        /// <returns>New stream objects, or <c>null</c>.</returns>
        private static List<MediaStream>? Copy(IReadOnlyList<MediaStream>? streams, bool forceDeinterlace)
        {
            if (streams == null)
            {
                return null;
            }

            var copies = new List<MediaStream>(streams.Count);
            foreach (MediaStream stream in streams)
            {
                bool isVideo = stream.Type == MediaStreamType.Video;
                copies.Add(new MediaStream
                {
                    Type = stream.Type,
                    Codec = stream.Codec,
                    Index = stream.Index,
                    IsDefault = stream.IsDefault,
                    Language = stream.Language,
                    Title = stream.Title,
                    IsHearingImpaired = stream.IsHearingImpaired,
                    Width = stream.Width,
                    Height = stream.Height,
                    AverageFrameRate = stream.AverageFrameRate,
                    RealFrameRate = isVideo && forceDeinterlace ? 50.0F : stream.RealFrameRate,
                    IsInterlaced = stream.IsInterlaced || (isVideo && forceDeinterlace),
                });
            }

            return copies;
        }

        private async Task<IReadOnlyList<MediaStream>?> LoadMediaStreamsAsync(string channelId, string channelUuid, CancellationToken cancellationToken)
        {
            var channelArgs = new Dictionary<string, object>
            {
                ["uuid"] = channelUuid,
                ["grid"] = 1,
                ["list"] = "services",
            };
            HTSMessage? channel = FirstEntry(await CallApiAsync("idnode/load", channelArgs, cancellationToken).ConfigureAwait(false));
            string? serviceUuid = FirstString(channel, "services");
            if (string.IsNullOrEmpty(serviceUuid))
            {
                _logger.LogInformation("[TVHclient] LiveStreamInfoProvider: channel {ChannelId} has no service in TVHeadend", channelId);
                return null;
            }

            var serviceArgs = new Dictionary<string, object>
            {
                ["uuid"] = serviceUuid,
            };
            HTSMessage? service = await CallApiAsync("service/streams", serviceArgs, cancellationToken).ConfigureAwait(false);
            if (service == null)
            {
                return null;
            }

            // "fstreams" is what TVHeadend delivers after its elementary stream filters,
            // "streams" everything it knows about the service.
            IList? elementaryStreams = GetListOrNull(service, "fstreams");
            if (elementaryStreams == null || elementaryStreams.Count == 0)
            {
                elementaryStreams = GetListOrNull(service, "streams");
            }

            IReadOnlyList<MediaStream>? streams = ToMediaStreams(elementaryStreams);
            if (streams == null)
            {
                _logger.LogInformation("[TVHclient] LiveStreamInfoProvider: no usable codec information for channel {ChannelId}", channelId);
                return null;
            }

            _logger.LogInformation(
                "[TVHclient] LiveStreamInfoProvider: channel {ChannelId} streams from TVHeadend: {Streams}",
                channelId,
                string.Join(", ", streams.Select(Describe)));
            return streams;
        }

        private async Task<HTSMessage?> CallApiAsync(string path, Dictionary<string, object> args, CancellationToken cancellationToken)
        {
            var request = new HTSMessage { Method = "api" };
            request.PutField("path", path);
            request.PutField("args", args);

            var runner = new TaskWithTimeoutRunner<HTSMessage>(_requestTimeout);
            TaskWithTimeoutResult<HTSMessage> result = await runner.RunWithTimeout(Task.Run(
                () =>
                {
                    var responseHandler = new LoopBackResponseHandler();
                    _htsConnectionHandler.SendMessage(request, responseHandler);
                    return responseHandler.GetResponse();
                },
                cancellationToken)).ConfigureAwait(false);

            if (result.HasTimeout)
            {
                _logger.LogWarning("[TVHclient] LiveStreamInfoProvider: TVHeadend API call {Path} timed out", path);
                return null;
            }

            HTSMessage reply = result.Result;
            if (reply.ContainsField("noaccess"))
            {
                _logger.LogWarning("[TVHclient] LiveStreamInfoProvider: TVHeadend denied API call {Path}, the TVHeadend user needs admin rights", path);
                return null;
            }

            if (reply.ContainsField("error"))
            {
                _logger.LogWarning("[TVHclient] LiveStreamInfoProvider: TVHeadend API call {Path} failed: {Error}", path, reply.GetString("error"));
                return null;
            }

            return GetMap(reply, "response");
        }

        private static IReadOnlyList<MediaStream>? ToMediaStreams(IList? elementaryStreams)
        {
            if (elementaryStreams == null)
            {
                return null;
            }

            var video = new List<MediaStream>();
            var audio = new List<MediaStream>();
            bool unknownVideo = false;

            foreach (object item in elementaryStreams)
            {
                if (item is not HTSMessage es)
                {
                    continue;
                }

                string type = es.GetString("type", string.Empty) ?? string.Empty;
                if (IsVideoType(type))
                {
                    string? codec = MapVideoCodec(type);
                    if (codec == null)
                    {
                        unknownVideo = true;
                    }
                    else
                    {
                        video.Add(ToVideoStream(es, codec));
                    }
                }
                else
                {
                    // Audio codecs Jellyfin has no name for (e.g. AC-4) are left out. The client only
                    // needs one audio track it can decode, and Jellyfin picks among the known ones.
                    string? codec = MapAudioCodec(type);
                    if (codec != null)
                    {
                        audio.Add(ToAudioStream(es, codec));
                    }
                }
            }

            // A video codec Jellyfin cannot judge could lead to direct play on a client that cannot
            // decode it, so such channels keep the ffmpeg path. So do radio channels (no video).
            if (video.Count == 0 || unknownVideo || audio.Count == 0)
            {
                return null;
            }

            // The main programme audio is the default: the first track without a special audio type.
            MediaStream mainAudio = audio.FirstOrDefault(stream => !stream.IsHearingImpaired && string.IsNullOrEmpty(stream.Title)) ?? audio[0];
            mainAudio.IsDefault = true;

            var result = new List<MediaStream>(video.Count + audio.Count);
            result.Add(video[0]);
            result.AddRange(audio);
            return result;
        }

        private static MediaStream ToVideoStream(HTSMessage es, string codec)
        {
            int width = es.GetInt("width", 0);
            int height = es.GetInt("height", 0);
            int frameDuration = es.GetInt("duration", 0);
            float? frameRate = frameDuration > 0
                ? (float)Math.Round((double)MpegTsClockRate / frameDuration, 3)
                : null;

            // The index inside the stream TVHeadend sends is not known (Index = -1), so stream
            // selection stays with ffmpeg whenever Jellyfin has to transcode.
            return new MediaStream
            {
                Type = MediaStreamType.Video,
                Codec = codec,
                Index = -1,
                IsDefault = true,
                Width = width > 0 ? width : null,
                Height = height > 0 ? height : null,
                AverageFrameRate = frameRate,
                RealFrameRate = frameRate,
                IsInterlaced = IsLikelyInterlaced(height, frameRate),
            };
        }

        private static MediaStream ToAudioStream(HTSMessage es, string codec)
        {
            string? language = es.GetString("language", null);
            int audioType = es.GetInt("audio_type", 0);

            // ISO/IEC 13818-1 audio types: 2 = hearing impaired, 3 = visual impaired commentary.
            return new MediaStream
            {
                Type = MediaStreamType.Audio,
                Codec = codec,
                Index = -1,
                Language = string.IsNullOrWhiteSpace(language) ? null : language,
                IsHearingImpaired = audioType == 2,
                Title = audioType == 3 ? "Audio description" : null,
            };
        }

        /// <summary>
        /// Guesses whether a broadcast video stream is interlaced.
        /// </summary>
        /// <remarks>
        /// TVHeadend does not store the scan type. DVB broadcasts 720p only progressive, and at
        /// 25 or 30 frames per second (576i, 1080i) practically always interlaced, while 50 or 60
        /// frames per second means progressive. When nothing is known, interlaced is the safe answer,
        /// as it was in the plugin's placeholder streams.
        /// </remarks>
        /// <param name="height">The video height, or 0 when unknown.</param>
        /// <param name="frameRate">The frame rate, if known.</param>
        /// <returns><c>true</c> if the stream is probably interlaced.</returns>
        private static bool IsLikelyInterlaced(int height, float? frameRate)
        {
            if (height == 720)
            {
                return false;
            }

            if (frameRate.HasValue)
            {
                return frameRate.Value < 40.0F;
            }

            return true;
        }

        private static bool IsVideoType(string type)
        {
            return type switch
            {
                "MPEG2VIDEO" or "H264" or "HEVC" or "VP8" or "VP9" or "THEORA" or "MPEG4VIDEO" => true,
                _ => false,
            };
        }

        private static string? MapVideoCodec(string type)
        {
            return type switch
            {
                "MPEG2VIDEO" => "mpeg2video",
                "H264" => "h264",
                "HEVC" => "hevc",
                "VP8" => "vp8",
                "VP9" => "vp9",
                "THEORA" => "theora",
                _ => null,
            };
        }

        private static string? MapAudioCodec(string type)
        {
            return type switch
            {
                "MPEG2AUDIO" => "mp2",
                "AC3" => "ac3",
                "EAC3" => "eac3",
                "AAC" => "aac",
                "AAC-LATM" => "aac_latm",
                "VORBIS" => "vorbis",
                "OPUS" => "opus",
                "FLAC" => "flac",
                _ => null,
            };
        }

        private static string Describe(MediaStream stream)
        {
            if (stream.Type == MediaStreamType.Video)
            {
                string scan = stream.IsInterlaced ? "i" : "p";
                return string.Create(CultureInfo.InvariantCulture, $"{stream.Codec} {stream.Width}x{stream.Height} {stream.RealFrameRate}{scan}");
            }

            string mark = stream.IsDefault ? "*" : string.Empty;
            return string.Create(CultureInfo.InvariantCulture, $"{stream.Codec}({stream.Language}){mark}");
        }

        private static HTSMessage? FirstEntry(HTSMessage? response)
        {
            IList? entries = response == null ? null : GetListOrNull(response, "entries");
            return entries is { Count: > 0 } ? entries[0] as HTSMessage : null;
        }

        private static string? FirstString(HTSMessage? message, string name)
        {
            IList? values = message == null ? null : GetListOrNull(message, name);
            return values is { Count: > 0 } ? values[0]?.ToString() : null;
        }

        private static IList? GetListOrNull(HTSMessage message, string name)
        {
            return message.ContainsField(name) ? message.GetList(name) : null;
        }

        private static HTSMessage? GetMap(HTSMessage message, string name)
        {
            foreach (KeyValuePair<string, object> field in message)
            {
                if (string.Equals(field.Key, name, StringComparison.Ordinal))
                {
                    return field.Value as HTSMessage;
                }
            }

            return null;
        }

        private sealed class CacheEntry
        {
            public CacheEntry(IReadOnlyList<MediaStream>? streams, DateTime expires)
            {
                Streams = streams;
                Expires = expires;
            }

            public IReadOnlyList<MediaStream>? Streams { get; }

            public DateTime Expires { get; }
        }
    }
}
