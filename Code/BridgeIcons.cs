using System.Collections.Generic;
using UnityEngine;

namespace WbMcBridge
{
    // Draw at the same resolution as the toolbar. All windows share these sprites.
    internal static class BridgeIcons
    {
        private static readonly Dictionary<char, Color32> Palette = new Dictionary<char, Color32> {
            ['#'] = new Color32(9,16,33,255), ['s'] = new Color32(55,68,94,255),
            ['b'] = new Color32(102,142,177,255), ['a'] = new Color32(169,217,235,255),
            ['w'] = new Color32(248,250,226,255), ['t'] = new Color32(27,141,137,255),
            ['m'] = new Color32(74,233,184,255), ['g'] = new Color32(86,161,65,255),
            ['l'] = new Color32(184,234,91,255), ['y'] = new Color32(255,212,98,255),
            ['o'] = new Color32(226,137,56,255), ['d'] = new Color32(127,70,55,255),
            ['r'] = new Color32(248,74,49,255), ['h'] = new Color32(150,36,48,255),
            ['v'] = new Color32(126,70,189,255), ['p'] = new Color32(232,156,255,255)
        };

        private static Sprite Draw(params string[] rows)
        {
            var tex = new Texture2D(16,16,TextureFormat.RGBA32,false) { filterMode=FilterMode.Point };
            var pixels = new Color32[256];
            for (int y=0; y<rows.Length; y++)
                for (int x=0; x<rows[y].Length; x++)
                    if (rows[y][x]!='.') pixels[(15-y)*16+x]=Palette[rows[y][x]];
            tex.SetPixels32(pixels);
            tex.Apply(false,true);
            return Sprite.Create(tex,new Rect(0,0,16,16),new Vector2(.5f,.5f),1);
        }

        internal static readonly Sprite Server = Draw(
            "................",
            "..############..",
            ".#wwwwwwwwwwwa#.",
            ".#abbbbbbbbbbb#.",
            ".#smmssss###ss#.",
            ".#sttssss###ss#.",
            ".#bbbbbbbbbbbb#.",
            "..############..",
            ".#aaaaaaaaaaab#.",
            ".#smmssss###ss#.",
            ".#sttssss###ss#.",
            ".#bbbbbbbbbbbb#.",
            "..############..",
            "...##......##...");

        internal static readonly Sprite Install = Draw(
            "......####......",
            ".....#wmmm#.....",
            ".....#wmmm#.....",
            ".....#wmmm#.....",
            "..####wmmm####..",
            "..#wmmmmmmmmt#..",
            "...#wmmmmmmt#...",
            "....#wmmmmt#....",
            ".##..#wmmt#..##.",
            "#wa#..#mt#..#wa#",
            "#ab#...##...#ab#",
            "#ab##########ab#",
            "#aaaaaaaabbbbbb#",
            "#ssbbbbbbsssyls#",
            ".##############.");

        internal static readonly Sprite Terrain = Draw(
            "................",
            "....##.....yyy..",
            "...#ww#...ywwyy.",
            "...#wwa#..ywwyy.",
            "..#wwwaa#..yyy..",
            "..#wbwaa#.##....",
            ".#bbbsba##ww#...",
            ".#bbsbsb#wwaa#..",
            "#bbsbssbsbbaaa#.",
            "#bllggssssgllgg#",
            ".lgggllggglgggg.",
            "..gggmaaaatggg..",
            "...ttttmmmaa....",
            "....aammmtttt...",
            "......ttmm......");

        internal static readonly Sprite Styles = Draw(
            ".............##.",
            "............#wy#",
            "...........#wyo#",
            "..........#wyo#.",
            ".........#wyo#..",
            "........#wyo#...",
            ".......#wao#....",
            "......#waa#.....",
            "....##bba#......",
            "...#wppb#.......",
            "..#wppvv#.......",
            "..#ppvv#........",
            ".#ppvv#.........",
            "#pvvv#..........",
            ".####...........");

        internal static readonly Sprite Folder = Draw(
            "................",
            ".######.........",
            "#wyyyyy#........",
            "#yoooooy#######.",
            "#yodddooyyyyyyo#",
            "#yo###########o#",
            "#y#wwwwwwwwwww##",
            "#y#waaaaaaaaaa##",
            "#y##############",
            "#oyyyyyyyyyyyyy#",
            "#oyyyyyyyyyyyyo#",
            "#oyyyyyyyyyyyyo#",
            "#oooooooooooooo#",
            ".##############.");

        internal static readonly Sprite Copy = Draw(
            "..#########.....",
            ".#wwwwwwwwa#....",
            ".#waaaaaaaa#....",
            ".#wa##########..",
            ".#wa#wwwwwwwwa#.",
            ".#wa#waaaaaaaa#.",
            ".#wa#wa#####aa#.",
            ".#wa#waaaaaaaa#.",
            ".#wa#wa#####aa#.",
            ".#ab#waaaaaaaa#.",
            "..###wa###aaaa#.",
            "....#waaaaaaaa#.",
            "....#abbbbbbbb#.",
            ".....#########..");

        internal static readonly Sprite Grass = Draw(
            "......####......",
            "....##llll##....",
            "..##lllgllll##..",
            "##lllgllllgggg##",
            "#gllllggllggggt#",
            "#gggllllggggttt#",
            "#gogggggggtttdt#",
            "#oodgoogttdttds#",
            "#odoogodtddtssd#",
            "#ooooooddddsddd#",
            "#oodoboddssddsd#",
            ".#oodoodddsddd#.",
            "..##ooodddsd##..",
            "....##oddd##....",
            "......####......");

        internal static readonly Sprite Lava = Draw(
            "........#.......",
            "....r..#r#......",
            "......#ro#..o...",
            "..#..#ryor#.....",
            ".#r##rywyr##r#..",
            ".#roroyyyroyor#.",
            "#hroyyyoyyyorrh#",
            "#hhrooyyyorhhhh#",
            "#shhhroyorhhssh#",
            "#hshhroyohhshhh#",
            "#shhhroyohshhsh#",
            ".#shhroyohhssh#.",
            "..##hroyohsh##..",
            "....##rorh##....",
            "......####......");

        internal static readonly Sprite End = Draw(
            "...p....p.......",
            "..pwp..pwp...v..",
            "...p..pvwvp.....",
            ".....#vpwpv#....",
            "...s..#vpv#.s...",
            "...#...#v#..#...",
            "..s#s...#..s#s..",
            "..s#s......s#s..",
            ".#s#swwyywws#s#.",
            "#wwyyyywwyyyyww#",
            ".#yoyyyyyyyyoy#.",
            "..##oooyoyoo##..",
            "....##dooos#....",
            "..v...#so#...p..",
            ".......##.......");
    }
}
