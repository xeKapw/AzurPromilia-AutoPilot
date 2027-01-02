using Apap.Games.AzurPromilia;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void SusuRoutes()
    {
        // Small independent geometry fixture: a sparse scene fallback and a rotated atlas.
        var map = """
            {"format":"apmap/4","map":{"areas":[
              {"id":101000,"sceneId":101,"mapOffset":[0,0],"mapRotation":0,"sceneSize":[100,100]},
              {"id":100000,"sceneId":100,"mapOffset":[10,20],"mapRotation":180,"sceneSize":[100,100],"name":"@0"}]},
              "i18n":{"text":{"c":[["Fixture area","Gathering hut"]]}},
              "entities":{"$n":2,"$col":["name"],"c":[["@1","Trail"]]},"entityExtra":{"challenge":
                {"$n":1,"$col":["e","end","links"],"$d":["e"],"c":[[7],{"$s":[0,[-2,5,3]]},[[[2,-4,1]]]]}},"spots":{
                "collection":{"$n":2,"$col":["id","e","area","scene","wx","wz"],"$d":["id","wx","wz"],
                  "c":[[20,1],[0,1],{"$s":[1,100000]},[100,null],[2000,500],[1000,500]]},
                "oculus":{"$n":1,"$col":["id","scene","wx","wz","end"],"$d":[],
                  "c":[[30],[100],[2200],[1200],{"$s":[0,[5,7,-3]]}]},
                "exploreChallenge":{"$n":1,"$col":["id","e","scene","wx","wz"],"$d":[],
                  "c":[[40],[7],[100],[2500],[1500]]},
                "chest":{"$n":1,"$col":["id","scene","wx","wz","links"],"$d":[],
                  "c":[[50],[100],[1800],[1500],{"$s":[0,[[-4,2]]]}]},
                "transfer":{"$n":2,"$col":["id","scene","wx","wz"],"$d":["id"],
                  "c":[[10,1],[100,100],[0,1000],[0,1000]]}}}
            """u8.ToArray();
        var data = Encoding.UTF8.GetBytes("""
            {"key":"map-digest","scenes":{"101":{"all":{},"defaults":[]},"100":{
              "all":{"@all/100/100000":[[["collection.20"],"transfer.10"],
                [["collection.21","oculus.30~100","exploreChallenge.40~100","chest.50~100"],"transfer.11"]]},
              "defaults":[{"id":"@chest/100","segs":[{"s":"transfer.10","o":["collection.20","collection.21"],"v":["transfer.11"]},
                {"o":["chest.50~100"],"v":[]}]},
                {"id":"@eggThief/100","segs":[{"o":["collection.21"],"v":[]}]}]}}}
            """.Replace("map-digest", Convert.ToHexStringLower(SHA256.HashData(map)), StringComparison.Ordinal));
        var catalog = SusuCatalog.Parse(map, data);
        var routes = catalog.Routes;
        Check(routes.Length == 3 && routes[0].MapId == "sprout-valley" && routes[0].Area == "Fixture area", "Susu area reference");
        Check(routes[0].Legs is [[{ Number: 0 }, { Number: 1 }], [{ Number: 0 }, { Number: 2 }, ..]] &&
            routes[1].Legs is [[{ Number: 0 }, { Number: 1 }], [{ Number: 0 }, { Number: 2 }], [{ Number: 3 }]],
            "Susu explicit and intermediate transfers both break the line and preserve numbering");
        Check(routes[2].Legs is [[{ Number: 1 }]], "single target without transfer");
        Check(routes[0].SegmentStarts is [0, 1] && routes[1].SegmentStarts is [0, 2] &&
            routes[1].Colors is ["#7fb8ff", "#7fb8ff", "#b28cff"] && routes[2].Colors is ["#7fb8ff"],
            "Susu colors and bounds follow upstream segments across transfers");
        Check(routes[1].SegmentCount == 2 && routes[1].SegmentLegs(0).SequenceEqual([0, 1]) &&
            routes[1].SegmentLegs(1).SequenceEqual([2]) && !routes[1].SegmentLegs(2).Any(),
            "Susu segment selection keeps all of its legs and excludes adjacent segments");
        Check(catalog.Version == 2 && routes[1].Legs[0] is [{ Name: null }, { Name: "Gathering hut" }] &&
            routes[1].Legs[1][1].Name == "Trail" && routes[1].Legs[2][0].Name == null,
            "Susu segment targets use entity labels and allow missing names");
        var p = routes[0].Legs[1][1].Position(new AtlasInfo("sprout-valley", Width: 1400, Height: 1400, MetersPerPixel: .25));
        Close(p.X, 122.5, "Susu delta X, rotated and scaled to atlas");
        Close(p.Y, 157.5, "Susu delta Z, rotated and scaled to atlas");
        var leg = routes[0].Legs[1];
        Close(leg[2].Exit!.Value.X, .33, "Susu sparse astral exit X after rotation");
        Close(leg[2].Exit!.Value.Y, .39, "Susu sparse astral exit Y after rotation");
        Close(leg[3].Exit!.Value.X, .37, "Susu challenge exit joined by entity index");
        Close(leg[3].Exit!.Value.Y, .48, "Susu challenge exit uses horizontal world offset");
        Close(leg[3].Branches!.Single().X, .33, "Susu challenge branch X ignores sequence number");
        Close(leg[3].Branches!.Single().Y, .41, "Susu challenge branch Y");
        Close(leg[4].Branches!.Single().X, .46, "Susu chest branch X");
        Close(leg[4].Branches!.Single().Y, .47, "Susu chest branch Y");

        var legacy = JsonSerializer.Deserialize<SusuCatalog>("""
            {"updated":"2026-12-31T00:00:00Z","routes":[{"id":"@chest/100","mapId":"sprout-valley","kind":"chest","area":"",
              "legs":[[{"x":0.5,"y":0.5,"number":1}]]}]}
            """, JsonSerializerOptions.Web)!.Checked();
        Check(legacy.Version == 1 && legacy.Routes[0].SegmentStarts == null && legacy.Routes[0].Colors is ["#ffd700"] &&
            legacy.Routes[0].SegmentLegs(0).SequenceEqual([0]), "Susu old cache remains readable");
        bool rejected = false;
        try { SusuCatalog.Parse([.. map, (byte)' '], data); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "Susu rejects a mismatched map digest before importing a route");
    }
}
