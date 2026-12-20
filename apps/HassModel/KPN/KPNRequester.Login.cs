using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Configuration;
using System.Text.Json;

namespace KPNAPIPoll
{
    internal partial class KPNRequester
    {
        private const string client_id = "dtLWqtxw84z2hkPAb3vzJb1gmVbg1xnJoB0vnFTX";
        private const string client_idWeb = "patHWjVx5dSN3QEbAdJRzjZ6jdCcusvMhlvfcc4N";
        const string cigateway_login = "https://api.kpn.com/cigateway/v2/login?mijnkpnapp_version=6.13.0&mijnkpnapp_buildnr=9273";
        const string cigateway_redirectToApp = "https://api.kpn.com/cigateway/v1/redirectToApplication?mijnkpnapp_version=6.13.0&mijnkpnapp_buildnr=9273";
        const string appToken = "https://api.kpn.com/auth/v1/token";

        private const string appUserAgent = "MijnKPN/6.13.0(nl.kpn.mijn; build:9273; Android 9)";
        private const string cigatewayUserAgent = "Mozilla/5.0 (Linux; Android 9; Android SDK built for x86_64 Build/PSR1.180720.122; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/69.0.3497.100 Mobile Safari/537.36";

        struct appTokenCache
        {
            public DateTime expiry { get; set; }
            public string accessToken { get; set; }
            public string refreshToken { get; set; }
            public string csrfSessionKey { get; set; }
            public Cookie mijnSessionId { get; set; }
        }

        private string authHeader = "";
        private string csrfSessionKey = "";
        // Serializes login/refresh: a 401 from the 10-minute usage poll and a
        // 5-minute login retry can otherwise race on the same single-use
        // refresh token, which kills the token chain.
        private readonly System.Threading.SemaphoreSlim _loginGate = new(1, 1);

        public async Task DoLoginAsync()
        {
            await _loginGate.WaitAsync();
            try
            {
                await DoLoginCoreAsync();
            }
            finally
            {
                _loginGate.Release();
            }
        }

        private async Task DoLoginCoreAsync()
        {
            if (File.Exists(AppTokenCacheFile))
            {
                // we have token we can potentially refresh

                var cacheData = JsonSerializer.Deserialize<appTokenCache>(File.ReadAllText(AppTokenCacheFile));

                if (cacheData.expiry > DateTime.Now.AddMinutes(2)) // still valid for atleast 2 minuets
                {
                    Log("Load AppToken from cache");

                    authHeader = $"Bearer {cacheData.accessToken}";
                    csrfSessionKey = cacheData.csrfSessionKey;
                    cookies.Add(cacheData.mijnSessionId);
                    return;
                }

                Log("AppToken cache expired, try refresh");

                Retry:
                try
                {
                    //Dns.GetHostAddresses("mijn.kpn.com"); // Maybe that helps with name resolution failure spam, force it to try to resolve. instead of accepting that cache says it doesn't work

                    if (GetRefreshAppToken(cacheData.refreshToken))
                        return;
                }
                catch (WebException ex)
                {
                    Log($"Ex {ex.Status}");
                    if (ex.Status == WebExceptionStatus.NameResolutionFailure)
                        goto Retry;

                    // Transient failure (5xx, timeout, network): the refresh
                    // token may still be good. Do NOT start a full login now —
                    // that needs a 2FA SMS and can revoke the stored token.
                    // Leave the cache alone; the next poll retries the refresh.
                    Log("token refresh temporarily failed — keeping the stored token and retrying on the next poll");
                    return;
                }


                // Refresh failed, need to do full flow
            }

            string appTokenCode = await GetLoginTokenAsync();
            GetNewAppToken(ref appTokenCode);
        }

        struct DynResLoginToken
        {
            public string status { get; set; }
            public string redirect_url { get; set; }
        }

        struct DynResChallengeRequest
        {
            public string challenge_id { get; set; }
            public string challenge_request { get; set; }
        }

        struct DynResChallengeId
        {
            public string challenge_id { get; set; }
            public int timeout_seconds { get; set; }
        }

        public async Task<string> GetLoginTokenAsync(bool force = false)
        {
            // cigateway has its own cookie store, the session id we have is only temporary

            var cookies = new CookieContainer(); // Create cookies!

            // Base cookies that are always present
            cookies.Add(new Cookie("mijnkpnapp", "1", "/", domain: "kpn.com"));
            cookies.Add(new Cookie("mijnkpnapp_locale", "en", "/", domain: "kpn.com"));
            cookies.Add(new Cookie("mijnkpnapp_colorscheme", "light", "/", domain: "kpn.com"));


            /*
            if (File.Exists(LoginCacheFile) && !force)
            {
                JObject cacheData = JObject.Parse(File.ReadAllText(LoginCacheFile));

                var expiryTime = cacheData["expiry"].ToObject<DateTime>();

                if (expiryTime > DateTime.Now) // still valid
                {
                    // load cookies
                    Log("Load login from cache");

                    csrfSessionKey = cacheData["csrfSession"].ToObject<string>();
                    var sessionCookie = cacheData["cookie"].ToObject<Cookie>();
                    cookies.Add(sessionCookie);
                    return;
                }
                else
                    Log("Login cache expired");
            }
            */
            // Login and get session id into our cookies

            string csrfSessionKey = "";
            string mfaChallengeID = null;
            int mfaChallengeTimeoutSeconds = 600;

            {
                var request = WebRequest.Create(cigateway_login) as HttpWebRequest;
                request.CookieContainer = cookies; // Assign it some cookies 

                request.ContentType = "application/json";
                request.Method = "POST";
                request.Referer = "https://inloggen.kpn.com/";
                request.Headers.Add("x-requested-with", "nl.kpn.mijn");
                request.UserAgent = cigatewayUserAgent;

                string username = _cfg["KPN:Username"];
                string password = _cfg["KPN:Password"];

                string bodyContent = $"{{ " +
                                     $"\"username\": \"{username}\", " +
                                     $"\"password\": \"{System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(password))}\"" +
                                     $"}}";

                byte[] bytes = Encoding.ASCII.GetBytes(bodyContent);
                request.ContentLength = bytes.Length;
                using (Stream loginStream = request.GetRequestStream())
                {
                    loginStream.Write(bytes, 0, bytes.Length);
                }

                using var response = request.GetResponse();
                csrfSessionKey = response.Headers.Get("csrf-session-key");

                // Response are set cookies for KSR and sessionid
                // expected body
                /*
                {
                    "status": "ok",
                    "status_reason": null
                }
                */

                // Response contains set cookies for KSR and sessionid

                using (StreamReader sr = new StreamReader(response.GetResponseStream()))
                {
                    var result = sr.ReadToEnd();//Read logged in webpage
                    _log.Info(result);

                    if (result.Contains("2fa_required"))
                    {
                        var res = JsonSerializer.Deserialize<DynResChallengeId>(result);
                        mfaChallengeID = res.challenge_id;
                        mfaChallengeTimeoutSeconds = res.timeout_seconds;
                    }
                }
            }


            {
                // result = "{\"status\":\"incomplete\",\"status_reason\":\"2fa_required\",\"allowed_methods\":{\"SMS\":\"0622*****3\"},\"challenge_id\":\"c1177e6c-7ca6-4ad7-aed9-c068a63a3b7c\",\"timeout_seconds\":600}"
                // FUCK.

                string challengeRequest;

                if (!string.IsNullOrEmpty(mfaChallengeID))
                {
                    // Get challenge request

                    /// POST https://api.kpn.com/cigateway/v2/login-challenge/sms/init
                    // Body {"challenge_id":"c1177e6c-7ca6-4ad7-aed9-c068a63a3b7c"}


                    {
                        var request = WebRequest.Create("https://api.kpn.com/cigateway/v2/login-challenge/sms/init") as HttpWebRequest;
                        request.CookieContainer = cookies; // Assign it some cookies 

                        request.ContentType = "application/x-www-form-urlencoded";
                        request.Method = "POST";
                        request.Referer = "https://inloggen.kpn.com/";
                        request.ContentType = "application/json";
                        request.Headers.Add("csrf-session-key", csrfSessionKey);
                        request.UserAgent = cigatewayUserAgent;

                        byte[] bytes = Encoding.ASCII.GetBytes($"{{\"challenge_id\":\"{mfaChallengeID}\"}}");
                        request.ContentLength = bytes.Length;
                        using (Stream loginStream = request.GetRequestStream())
                        {
                            loginStream.Write(bytes, 0, bytes.Length);
                        }

                        // Resp {"challenge_id":"1c90e7bb-9165-406e-9c4b-08951ac50ddf","challenge_request":"82f80bde-71c0-4188-ba5d-cf130746f1b1"}

                        try
                        {
                            using (WebResponse getResponse = request.GetResponse())
                            {
                                using (StreamReader sr = new StreamReader(getResponse.GetResponseStream()))
                                {
                                    var result = sr.ReadToEnd();
                                    var res = JsonSerializer.Deserialize<DynResChallengeRequest>(result);
                                    challengeRequest = res.challenge_request;
                                }
                            }
                        }
                        catch (System.Net.WebException exception)
                        {
                            Log($"2FA challenge init threw: ${exception.ToString()}");
                            throw;
                        }
                    }

                    // Wait for the code over the whole challenge window, from
                    // two sources at once: the router's SMS inbox (multipart
                    // delivery there is staggered — segments can land minutes
                    // apart — so a short wait misses them) and the manual HA
                    // helper a human fills from the phone. First hit wins.
                    int codeWindow = mfaChallengeTimeoutSeconds > 0 ? mfaChallengeTimeoutSeconds : 600;
                    using var codeWait = new System.Threading.CancellationTokenSource();
                    Task<string?> inboxWait = _zyxel is not null
                        ? GetTwoFactorCodeFromSmsAsync(TimeSpan.FromSeconds(codeWindow), codeWait.Token)
                        : Task.FromResult<string?>(null);
                    Task<string?> manualWait = GetManualCodeFromHaAsync(codeWindow, codeWait.Token);
                    Task<string?> first = await Task.WhenAny(inboxWait, manualWait);
                    codeWait.Cancel();
                    string? challengeResponseCode = first.Result;
                    await Task.WhenAll(inboxWait, manualWait);   // observe the loser; cancel => null
                    if (challengeResponseCode is null)
                        throw new InvalidOperationException(
                            $"2FA: no code from the router inbox or {ManualCodeEntity} — login failed");

                    // POST https://api.kpn.com/cigateway/v2/login-challenge/sms/validate
                    // {"challenge_id":"1c90e7bb-9165-406e-9c4b-08951ac50ddf","challenge_request":"82f80bde-71c0-4188-ba5d-cf130746f1b1","challenge_response":"48518","remember_device":true}

                    {
                        var request = WebRequest.Create("https://api.kpn.com/cigateway/v2/login-challenge/sms/validate") as HttpWebRequest;
                        request.CookieContainer = cookies; // Assign it some cookies 

                        request.ContentType = "application/x-www-form-urlencoded";
                        request.Method = "POST";
                        request.Referer = "https://inloggen.kpn.com/";
                        request.ContentType = "application/json";
                        request.Headers.Add("csrf-session-key", csrfSessionKey);
                        request.UserAgent = cigatewayUserAgent;

                        byte[] bytes = Encoding.ASCII.GetBytes($"{{\"challenge_id\":\"{mfaChallengeID}\",\"challenge_request\":\"{challengeRequest}\",\"challenge_response\":\"{challengeResponseCode}\",\"remember_device\":true}}");
                        request.ContentLength = bytes.Length;
                        using (Stream loginStream = request.GetRequestStream())
                        {
                            loginStream.Write(bytes, 0, bytes.Length);
                        }

                        // Resp {"challenge_id":"1c90e7bb-9165-406e-9c4b-08951ac50ddf","challenge_request":"82f80bde-71c0-4188-ba5d-cf130746f1b1"}

                        try
                        {
                            using (WebResponse getResponse = request.GetResponse())
                            {
                                using (StreamReader sr = new StreamReader(getResponse.GetResponseStream()))
                                {
                                    var result = sr.ReadToEnd();
                                    // 
                                }
                            }
                        }
                        catch (System.Net.WebException exception)
                        {
                            Log($"2FA challenge init threw: ${exception.ToString()}");
                            throw;
                        }
                    }
                }





            }


            // Results in Cookies for KSR and sessionid
            // KSR is a JWT token, usually AES256 encrypted

            // We can now translate that sessionid into a real token
            {
                var request = WebRequest.Create(cigateway_redirectToApp) as HttpWebRequest;
                request.CookieContainer = cookies; // Assign it some cookies 

                request.ContentType = "application/x-www-form-urlencoded";
                request.Method = "POST";
                request.Referer = "https://inloggen.kpn.com/";
                request.Headers.Add("x-requested-with", "nl.kpn.mijn");
                request.Headers.Add("csrf-session-key", csrfSessionKey);
                request.UserAgent = cigatewayUserAgent;

                byte[] bytes = Encoding.ASCII.GetBytes($"client_id={client_id}&redirect_uri=https%3A%2F%2Fmijn.kpn.com%2Foauth_redirect");
                request.ContentLength = bytes.Length;
                using (Stream loginStream = request.GetRequestStream())
                {
                    loginStream.Write(bytes, 0, bytes.Length);
                }

                // Response are new set cookies for KSR and sessionid
                // expected body
                /*
                {
                   "redirect_url": "https://mijn.kpn.com/oauth_redirect?code=oKxxxxmG",
                   "status": "ok"
                   }
                */

                try
                {
                    using (WebResponse getResponse = request.GetResponse())
                    {
                        using (StreamReader sr = new StreamReader(getResponse.GetResponseStream()))
                        {
                            var result = sr.ReadToEnd();//Read logged in webpage
                            _log.Info(result);

                            var res = JsonSerializer.Deserialize<DynResLoginToken>(result);

                            string redirUri = res.redirect_url;
                            string appTokenCode = redirUri.Substring(redirUri.IndexOf("code=") + 5);
                            // {
                            //     "status": "ok",
                            //     "redirect_url": "https://mijn.kpn.com/#/overzicht?&code=7MNvxxgdr"
                            // }

                            var cooks = cookies.GetCookies(new Uri("https://kpn.com/"));

                            if (cooks.Count < 1)
                            {
                                Log("Login failed, cookie count invalid");
                                return "";
                            }

                            return appTokenCode;
                        }
                    }
                }
                catch (System.Net.WebException exception)
                {
                    Log($"GetLoginToken threw: ${exception.ToString()}");
                    //// login again and retry
                    //if (exception.Status == WebExceptionStatus.ProtocolError &&
                    //    ((System.Net.HttpWebResponse)exception.Response).StatusCode == HttpStatusCode.Unauthorized)
                    //{
                    //
                    //    GetLoginToken(cookies, out csrfSessionKey, true);
                    //    GetAppInit(cookies, ref csrfSessionKey, out appTokenCode, true);
                    //}
                    //else
                        throw;
                }
            }

            throw new InvalidOperationException("login did not complete");
        }

        /// <summary>
        /// Reads the KPN 2FA code from the router's SMS inbox (format:
        /// "Je verificatiecode is 05022." / older "is je code 71354").
        /// The most recent matching SMS is used when it is at most
        /// 30 s old, otherwise new inbox messages are polled for up to 30 s.
        /// Returns null when nothing fresh arrives — the caller then falls
        /// back to the manual HA helper.
        /// </summary>
        private async Task<string?> GetTwoFactorCodeFromSmsAsync(TimeSpan timeout, System.Threading.CancellationToken ct)
        {
            if (_zyxel is null)
            {
                Log("no router attached — cannot read the 2FA code from the SMS inbox");
                return null;
            }

            try
            {
                return await _zyxel.WaitForSmsCodeAsync(
                    maxAge: TimeSpan.FromSeconds(30),
                    timeout: timeout,
                    ct: ct);
            }
            catch (System.OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                Log($"2FA SMS read failed: {ex.Message}");
                return null;
            }
        }

        // The 2FA code SMS reaches the phone reliably but only its first part
        // reaches the router's SIM, so a human pastes the code from the phone
        // into this helper while the challenge window is open.
        private const string ManualCodeEntity = "input_text.kpn_2fa_code";

        /// <summary>
        /// Waits up to <paramref name="challengeSeconds"/> (the KPN challenge
        /// window) for a code typed into <c>input_text.kpn_2fa_code</c>, polling
        /// every 2 s; runs in parallel with the router-inbox wait and is
        /// cancelled once that one wins. The helper is emptied at the start of
        /// the wait and again once consumed, so a code belonging to another
        /// challenge can neither leak in nor out. Returns null when nothing
        /// is entered or the wait was cancelled.
        /// </summary>
        private async Task<string?> GetManualCodeFromHaAsync(int challengeSeconds, System.Threading.CancellationToken ct)
        {
            if (_ha is null)
            {
                Log("no HA context — cannot wait for a manual 2FA code");
                return null;
            }

            int window = challengeSeconds > 0 ? challengeSeconds : 600;
            // Empty the helper first: codes are per challenge, so anything
            // still in the box (cancelled wait, HA restart) would win the
            // race below with a dead code.
            _ha.CallService("input_text", "set_value", data: new { entity_id = ManualCodeEntity, value = "" });
            _ha.CallService("notify", "persistent_notification", data: new
            {
                title = "KPN 2FA",
                message = $"KPN login is waiting for a 2FA code — if it does not arrive on its own, paste it into {ManualCodeEntity} (within {window / 60} min)."
            });

            var deadline = DateTime.UtcNow.AddSeconds(window);
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    string? value = _ha.GetState(ManualCodeEntity)?.State?.Trim();
                    if (!string.IsNullOrEmpty(value))
                    {
                        _ha.CallService("input_text", "set_value", data: new { entity_id = ManualCodeEntity, value = "" });
                        Log($"2FA code {value} taken from {ManualCodeEntity}");
                        return value;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
            }
            catch (System.OperationCanceledException) { return null; }

            Log($"2FA: no code entered in {ManualCodeEntity} within {window}s");
            return null;
        }

        struct DynResNewAppToken
        {
            public string access_token { get; set; }
            public string token_type { get; set; }
            public int expires_in { get; set; }
            public string refresh_token { get; set; }
            public string scope { get; set; }
            public string id_token { get; set; }
        }

        public void GetNewAppToken(ref string appTokenCode)
        {
            //if (File.Exists(AppTokenCacheFile) && !force)
            //{
            //    JObject cacheData = JObject.Parse(File.ReadAllText(AppTokenCacheFile));
            //
            //    var expiryTime = cacheData["expiry"].ToObject<DateTime>();
            //
            //    if (expiryTime > DateTime.Now) // still valid
            //    {
            //        Log("Load AppToken from cache");
            //
            //        oauthCookie = cacheData["cookie"].ToObject<Cookie>();
            //        cookies.Add(oauthCookie);
            //        return;
            //    }
            //    else
            //        Log("AppToken cache expired");
            //}


            // Cookie precondition
            // ci_device_uuid=12341234-1234-1234-1234-123412341234; mijnkpnapp=1; mijnkpnapp_locale=en; mijnkpnapp_colorscheme=light;


            var request = WebRequest.Create(appToken) as HttpWebRequest; //we know we get redirected too here, so just go there. 
            request.UserAgent = appUserAgent;
            request.Referer = "https://www.kpn.com/";
            request.CookieContainer = cookies; // Assign it some cookies
            request.ContentType = "application/x-www-form-urlencoded;charset=UTF-8";
            request.Method = "POST";

            var requestString = $"client_id={client_id}&code={appTokenCode}&grant_type=authorization_code&redirect_uri=https%3A%2F%2Fmijn.kpn.com%2Foauth_redirect&response_type=id_token+token";
            //var requestString = $"client_id={client_idWeb}&code={appTokenCode}&grant_type=authorization_code&redirect_uri=https://www.kpn.com/login-callback&response_type=id_token+token";
            var bytes = Encoding.ASCII.GetBytes(requestString);
            request.ContentLength = bytes.Length;
            using (Stream loginStream = request.GetRequestStream())
            {
                loginStream.Write(bytes, 0, bytes.Length);
            }


            try
            {
                using (WebResponse getResponse = request.GetResponse())
                {
                    using (StreamReader sr = new StreamReader(getResponse.GetResponseStream()))
                    {
                        var result = sr.ReadToEnd();//Read logged in webpage
                        _log.Info(result);

                        var res = JsonSerializer.Deserialize<DynResNewAppToken>(result);

                        //{
                        //    "access_token": "qPXJSJ",
                        //    "token_type": "Bearer",
                        //    "expires_in": 3600,
                        //    "refresh_token": "7HXZ2IW",
                        //    "scope": ""
                        //}
                        
                        authHeader = $"Bearer {(string) res.access_token}";
                        csrfSessionKey = getResponse.Headers.Get("csrf-session-key");

                        var expiresSeconds = (int)res.expires_in;

                        File.WriteAllText(AppTokenCacheFile, JsonSerializer.Serialize(new appTokenCache
                        {
                            expiry = DateTime.Now.AddSeconds(expiresSeconds),
                            accessToken = (string)res.access_token,
                            refreshToken = (string)res.refresh_token,
                            csrfSessionKey = csrfSessionKey,
                            mijnSessionId = cookies.GetCookies(new Uri("https://api.kpn.com/"))["sessionid"]
                        }));
                    }
                }
            }
            catch (System.Net.WebException exception)
            {
                Log($"GetNewAppToken threw: ${exception.ToString()}");

                using (StreamReader sr = new StreamReader(exception.Response.GetResponseStream()))
                {
                    var result = sr.ReadToEnd();//Read logged in webpage
                    _log.Error(result);
                }

                // login again and retry
                //if (exception.Status == WebExceptionStatus.ProtocolError &&
                //    ((System.Net.HttpWebResponse)exception.Response).StatusCode == HttpStatusCode.Unauthorized)
                //{
                //
                //    GetLoginToken(cookies, out csrfSessionKey, true);
                //    GetAppInit(cookies, ref csrfSessionKey, out appTokenCode, true);
                //    GetAppToken(cookies, ref csrfSessionKey, ref appTokenCode, out oauthCookie, true);
                //}
                //else
                    throw;
            }
        }


        struct DynResRefreshAppToken
        {
            public string access_token { get; set; }
            public string token_type { get; set; }
            public int expires_in { get; set; }
            public string refresh_token { get; set; }
            public string scope { get; set; }
            public string id_token { get; set; }
        }

        public bool GetRefreshAppToken(string refreshToken)
        {
            //if (File.Exists(AppTokenCacheFile) && !force)
            //{
            //    JObject cacheData = JObject.Parse(File.ReadAllText(AppTokenCacheFile));
            //
            //    var expiryTime = cacheData["expiry"].ToObject<DateTime>();
            //
            //    if (expiryTime > DateTime.Now) // still valid
            //    {
            //        Log("Load AppToken from cache");
            //
            //        oauthCookie = cacheData["cookie"].ToObject<Cookie>();
            //        cookies.Add(oauthCookie);
            //        return;
            //    }
            //    else
            //        Log("AppToken cache expired");
            //}


            // Cookie precondition
            // ci_device_uuid=12341234-1234-1234-1234-123412341234; mijnkpnapp=1; mijnkpnapp_locale=en; mijnkpnapp_colorscheme=light;


            var request = WebRequest.Create(appToken) as HttpWebRequest; //we know we get redirected too here, so just go there. 
            request.UserAgent = appUserAgent;
            request.CookieContainer = cookies; // Assign it some cookies 
            request.ContentType = "application/x-www-form-urlencoded";
            request.Method = "POST";



            // client_id={client_id}&code={appTokenCode}&code_verifier=&grant_type=authorization_code&redirect_uri=https://mijn.kpn.com/oauth_redirect&response_type=id_token+token

            //var bytes = Encoding.ASCII.GetBytes($"client_id={client_id}&grant_type=refresh_token&refresh_token={refreshToken}&redirect_uri=https%3A%2F%2Fmijn.kpn.com%2F%23%oauth_redirect");
            var bytes = Encoding.ASCII.GetBytes($"client_id={client_id}&grant_type=refresh_token&refresh_token={refreshToken}&redirect_uri=https%3A%2F%2Fwww.kpn.com%2Flogin-callback");
            request.ContentLength = bytes.Length;
            using (Stream loginStream = request.GetRequestStream())
            {
                loginStream.Write(bytes, 0, bytes.Length);
            }

            try
            {
                using (WebResponse getResponse = request.GetResponse())
                {
                    using (StreamReader sr = new StreamReader(getResponse.GetResponseStream()))
                    {
                        var result = sr.ReadToEnd();//Read logged in webpage
                       //Console.WriteLine(result);

                        var res = JsonSerializer.Deserialize<DynResRefreshAppToken>(result);


                        var stream = $"{res.id_token}";

                        //{
                        //    "access_token": "qPD1GaGruXXXcZPIh88KJSJ",
                        //    "token_type": "Bearer",
                        //    "expires_in": 3600,
                        //    "refresh_token": "7H2XRXXxZ2IW",
                        //    "scope": ""
                        //}

                        authHeader = $"Bearer {(string)res.access_token}";
                        csrfSessionKey = getResponse.Headers.Get("csrf-session-key");

                        var expiresSeconds = (int)res.expires_in;
                        File.WriteAllText(AppTokenCacheFile, JsonSerializer.Serialize(new appTokenCache
                        {
                            expiry = DateTime.Now.AddSeconds(expiresSeconds),
                            accessToken = (string)res.access_token,
                            // KPN rotates the refresh token on refresh; keep the
                            // current one when a response does not include a new one.
                            refreshToken = string.IsNullOrEmpty(res.refresh_token)
                                ? refreshToken
                                : (string)res.refresh_token,
                            csrfSessionKey = csrfSessionKey,
                            mijnSessionId = cookies.GetCookies(new Uri("https://api.kpn.com/"))["sessionid"]
                        }));
                        return true;
                    }
                }
            }
            catch (System.Net.WebException exception)
            {
                Log($"GetRefreshAppToken threw: ${exception.ToString()}");
                // login again and retry
                //if (exception.Status == WebExceptionStatus.ProtocolError &&
                //    ((System.Net.HttpWebResponse)exception.Response).StatusCode == HttpStatusCode.Unauthorized)
                //{
                //
                //    GetLoginToken(cookies, out csrfSessionKey, true);
                //    GetAppInit(cookies, ref csrfSessionKey, out appTokenCode, true);
                //    GetAppToken(cookies, ref csrfSessionKey, ref appTokenCode, out oauthCookie, true);
                //}
                //else
                //throw;
                authHeader = "";
                csrfSessionKey = "";

                // 400/401 means the refresh token itself was rejected → full
                // login (2FA) is needed. Anything else (5xx, timeout, 429,
                // network) is transient: rethrow so the caller keeps the token
                // and retries later instead of burning it on a full login.
                if (IsTransientRefreshFailure(exception))
                    throw;

                return false;
            }
        }

        private static bool IsTransientRefreshFailure(WebException ex)
        {
            if (ex.Response is HttpWebResponse resp)
            {
                int code = (int)resp.StatusCode;
                return code != 400 && code != 401;
            }
            return true;
        }


    }
}
