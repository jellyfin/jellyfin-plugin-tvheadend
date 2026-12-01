using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;
using TVHeadEnd.HTSP;

namespace TVHeadEnd.DataHelper
{
    public class ChannelDataHelper
    {
        private readonly ILogger<ChannelDataHelper> _logger;
        private readonly Dictionary<int, HTSMessage> _data;
        private readonly Dictionary<string, string> _piconData;
        private string _channelType4Other = "Ignore";
        private bool _includeUnnumberedChannels = true;

        public ChannelDataHelper(ILogger<ChannelDataHelper> logger)
        {
            _logger = logger;

            _data = new Dictionary<int, HTSMessage>();
            _piconData = new Dictionary<string, string>();
        }

        public void SetChannelType4Other(string? channelType4Other)
        {
            _channelType4Other = channelType4Other ?? "Ignore";
        }

        public void SetIncludeUnnumberedChannels(bool includeUnnumberedChannels)
        {
            _includeUnnumberedChannels = includeUnnumberedChannels;
        }

        public void Add(HTSMessage message)
        {
            lock (_data)
            {
                try
                {
                    int channelID = message.GetInt("channelId");
                    if (_data.TryGetValue(channelID, out var storedMessage))
                    {
                        if (storedMessage != null)
                        {
                            foreach (KeyValuePair<string, object> entry in message)
                            {
                                if (storedMessage.ContainsField(entry.Key))
                                {
                                    storedMessage.RemoveField(entry.Key);
                                }

                                storedMessage.PutField(entry.Key, entry.Value);
                            }
                        }
                        else
                        {
                            _logger.LogError("[TVHclient] ChannelDataHelper: updated data for channelID '{Id}' but no initial data found", channelID);
                        }
                    }
                    else
                    {
                        bool hasNumber = message.ContainsField("channelNumber") && message.GetInt("channelNumber") > 0;
                        if (hasNumber || _includeUnnumberedChannels)
                        {
                            _data.Add(channelID, message);
                        }
                        else
                        {
                            _logger.LogDebug(
                                "[TVHclient] ChannelDataHelper: ignoring channel '{Name}' (channelId {Id}) because it has no channel number",
                                message.ContainsField("channelName") ? message.GetString("channelName") : string.Empty,
                                channelID);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[TVHclient] ChannelDataHelper.Add: exception caught. HTSMessage: {M} ", message);
                }
            }
        }

        public string? GetChannelIcon4ChannelId(string channelId)
        {
            _piconData.TryGetValue(channelId, out string? result);
            return result;
        }

        /// <summary>
        /// Gets the full TVHeadend UUID of a channel, as sent in the HTSP field <c>channelIdStr</c>.
        /// </summary>
        /// <param name="channelId">The numeric HTSP channel id.</param>
        /// <returns>The UUID, or <c>null</c> if the channel is unknown or TVHeadend did not send it.</returns>
        public string? GetChannelUuid(string channelId)
        {
            if (!int.TryParse(channelId, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                return null;
            }

            lock (_data)
            {
                if (_data.TryGetValue(id, out HTSMessage? message) && message.ContainsField("channelIdStr"))
                {
                    return message.GetString("channelIdStr");
                }
            }

            return null;
        }

        public Task<IEnumerable<ChannelInfo>> BuildChannelInfos(CancellationToken cancellationToken)
        {
            return Task.Run<IEnumerable<ChannelInfo>>(() =>
            {
                lock (_data)
                {
                    List<ChannelInfo> result = new List<ChannelInfo>();
                    foreach (KeyValuePair<int, HTSMessage> entry in _data)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogDebug("[TVHclient] ChannelDataHelper.buildChannelInfos: call cancelled - returning partial list");
                            return result;
                        }

                        HTSMessage m = entry.Value;

                        try
                        {
                            ChannelInfo ci = new ChannelInfo();
                            ci.Id = string.Empty + entry.Key;

                            ci.ImagePath = string.Empty;

                            if (m.ContainsField("channelIcon"))
                            {
                                string? channelIcon = m.GetString("channelIcon");
                                bool uriCheckResult = Uri.TryCreate(channelIcon, UriKind.Absolute, out Uri? uriResult) && uriResult.Scheme == Uri.UriSchemeHttp;
                                if (uriCheckResult)
                                {
                                    ci.ImageUrl = channelIcon;
                                }
                                else if (channelIcon != null)
                                {
                                    ci.HasImage = true;
                                    _piconData.TryAdd(ci.Id, channelIcon);
                                }
                            }

                            if (m.ContainsField("channelName"))
                            {
                                string? name = m.GetString("channelName");
                                if (string.IsNullOrEmpty(name))
                                {
                                    continue;
                                }

                                ci.Name = m.GetString("channelName");
                            }

                            // TVHeadend reports 0 for channels without a number; leave Number
                            // empty in that case so Jellyfin sorts them by name.
                            if (m.ContainsField("channelNumber") && m.GetInt("channelNumber") > 0)
                            {
                                int channelNumber = m.GetInt("channelNumber");
                                ci.Number = string.Empty + channelNumber;
                                if (m.ContainsField("channelNumberMinor"))
                                {
                                    int channelNumberMinor = m.GetInt("channelNumberMinor");
                                    ci.Number = ci.Number + "." + channelNumberMinor;
                                }
                            }

                            bool serviceFound = false;
                            if (m.ContainsField("services"))
                            {
                                IList? tunerInfoList = m.GetList("services");
                                if (tunerInfoList != null && tunerInfoList.Count > 0)
                                {
                                    HTSMessage? firstServiceInList = tunerInfoList[0] as HTSMessage;
                                    if (firstServiceInList != null && firstServiceInList.ContainsField("type"))
                                    {
                                        string? type = firstServiceInList.GetString("type")?.ToLowerInvariant();
                                        switch (type)
                                        {
                                            case "radio":
                                                ci.ChannelType = ChannelType.Radio;
                                                serviceFound = true;
                                                break;
                                            case "sdtv":
                                            case "hdtv":
                                            case "fhdtv":
                                            case "uhdtv":
                                                ci.ChannelType = ChannelType.TV;
                                                ci.IsHD = type != "sdtv";
                                                serviceFound = true;
                                                break;
                                            case "other":
                                                switch (_channelType4Other.ToLowerInvariant())
                                                {
                                                    case "tv":
                                                        _logger.LogDebug("[TVHclient] ChannelDataHelper: map service tag 'Other' to 'TV'");
                                                        ci.ChannelType = ChannelType.TV;
                                                        serviceFound = true;
                                                        break;
                                                    case "radio":
                                                        _logger.LogDebug("[TVHclient] ChannelDataHelper: map service tag 'Other' to 'Radio'");
                                                        ci.ChannelType = ChannelType.Radio;
                                                        serviceFound = true;
                                                        break;
                                                    default:
                                                        _logger.LogDebug("[TVHclient] ChannelDataHelper: don't map service tag 'Other' - will be ignored");
                                                        break;
                                                }

                                                break;
                                            default:
                                                _logger.LogDebug("[TVHclient] ChannelDataHelper: unkown service tag '{Tag}' - will be ignored.", type);
                                                break;
                                        }
                                    }
                                }
                            }

                            if (!serviceFound)
                            {
                                _logger.LogDebug("[TVHclient] ChannelDataHelper: unable to detect service-type (tvheadend tag) from service list. HTSMessage: {M}", m.ToString());
                                continue;
                            }

                            _logger.LogDebug("[TVHclient] ChannelDataHelper: adding channel: {M}", ci.Name);

                            result.Add(ci);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "[TVHclient] ChannelDataHelper.BuildChannelInfos: exception caught. HTSMessage: {M}", m.ToString());
                        }
                    }

                    return result;
                }
            });
        }
    }
}
