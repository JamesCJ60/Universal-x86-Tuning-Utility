using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Universal_x86_Tuning_Utility.Scripts.Misc
{
    internal static class GetImages
    {
        internal static HttpRequestMessage SteamGridRequest(string endpoint)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "https://www.steamgriddb.com/api/v2/" + endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "33006ae9737e547251b1cff96e9e6ec9");
            return request;
        }

        public static string CleanFileName(string input)
        {
            string illegalChars = new string(System.IO.Path.GetInvalidFileNameChars()) + new string(System.IO.Path.GetInvalidPathChars());
            string pattern = "[" + Regex.Escape(illegalChars) + "]";
            return Regex.Replace(input, pattern, "_");
        }
    }
}
