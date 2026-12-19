// 将用户输入的中文和英文转换为离线识别模型使用的音素，并验证本地词典是否支持。
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;

internal static class WakePhrase
{
    internal const string Default = "嘿 Sky";
    private static readonly Lazy<Dictionary<string,string>> words = new(Load);
    private static readonly Lazy<HashSet<string>> tokens = new(() =>
        File.ReadLines("model/tokens.txt").Select(line=>line.Split(' ')[0]).ToHashSet());

    internal static string Normalize(string raw)
    {
        string value=Regex.Replace(raw.Normalize(NormalizationForm.FormKC).Trim(),@"\s+"," ");
        if(value.Length==0) throw new ArgumentException("请输入唤醒词，例如「小爱同学」。");
        if(value.Length>32) throw new ArgumentException("唤醒词最多 32 个字符。");
        if(!Regex.IsMatch(value,@"^[\u3400-\u9fffA-Za-z ]+$"))
            throw new ArgumentException("请使用汉字、英文字母或空格。数字请写成汉字。");
        return value;
    }

    internal static string Compile(string raw)
    {
        string value=Normalize(raw);
        if(Regex.IsMatch(value,@"^(嘿\s*|hey\s+)sky$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            return File.ReadAllText("model/keywords.txt");
        var lexicon=words.Value;
        var phones=new List<string>();
        foreach(Match match in Regex.Matches(value,@"[a-zA-Z]+|[\u3400-\u9fff]+"))
        {
            string part=match.Value;
            if(char.IsAsciiLetter(part[0]))
            {
                string word=part.ToUpperInvariant();
                if(word=="OPENAI") { phones.Add(lexicon["OPEN"]); word="AI"; }
                if(word is "AI" or "GPT" or "CHATGPT" or "PC" or "OK" || word.Length==1)
                {
                    if(word=="CHATGPT") { phones.Add(lexicon["CHAT"]); word="GPT"; }
                    if(word=="OK") { phones.Add("OW1 K EY1"); continue; }
                    foreach(char letter in word) phones.Add(letter=='A'?"EY1":lexicon[letter.ToString()]);
                }
                else if(lexicon.TryGetValue(word,out var pronunciation)) phones.Add(pronunciation);
                else if(part==word && word.Length<=5)
                    foreach(char letter in word) phones.Add(letter=='A'?"EY1":lexicon[letter.ToString()]);
                else throw new ArgumentException($"未收录「{part}」。英文单词请用空格分开，缩写可用大写。");
                continue;
            }
            for(int i=0;i<part.Length;)
            {
                int length=Math.Min(6,part.Length-i);
                while(length>0 && !lexicon.ContainsKey(part.Substring(i,length))) length--;
                if(length==0) throw new ArgumentException($"暂不支持「{part[i]}」的读音，请换一个同音字。");
                phones.Add(lexicon[part.Substring(i,length)]);
                i+=length;
            }
        }
        string text=string.Join(" ",phones);
        var segments=text.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(segments.Length<2) throw new ArgumentException("读音太短，请多加一两个字。");
        if(segments.Any(phone=>!tokens.Value.Contains(phone))) throw new ArgumentException("词典中存在不支持的音素，请换一个词。");
        var lines=new List<string>{text+" @Wake"};
        if(text.StartsWith("h ēi ")) lines.Add("HH EY1 "+text[5..]+" @HeyWake");
        if(text.StartsWith("HH EY1 ")) lines.Add("h ēi "+text[7..]+" @HeiWake");
        return string.Join("\n",lines)+"\n";
    }

    // ===== 私有方法 =====
    private static Dictionary<string,string> Load()
    {
        var dict=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var file in new[]{"model/zh.phone","model/en.phone"})
        foreach(var line in File.ReadLines(file))
        {
            int space=line.IndexOf(' ');
            if(space>0) dict.TryAdd(line[..space],line[(space+1)..].Trim());
        }
        return dict;
    }
}
