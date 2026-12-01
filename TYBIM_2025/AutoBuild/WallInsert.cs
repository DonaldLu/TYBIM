using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Segment = TYBIM_2025.AutoBuild.WallRegionGeometry.Segment;

namespace TYBIM_2025.AutoBuild
{
    internal sealed class WallInsert
    {
        internal const string Skip = "只建牆";
        internal Segment Span;
        internal string Kind, Use = Skip;
        internal FamilySymbol Symbol;
        internal XYZ SwingSide;

        internal static Dictionary<string, FamilySymbol> Types(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
            .Where(s => s.Category != null && s.Category.Id.Value == (long)BuiltInCategory.OST_Doors && s.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBasedHosted)
            .ToDictionary(s => (s.Category.Id.Value == (long)BuiltInCategory.OST_Doors ? "門 " : "窗 ") + s.FamilyName + " / " + s.Name + " [" + s.Id + "]");

        internal static void Add(List<WallInsert> items, Segment span, string kind, List<Segment> radii)
        {
            if (span.Length < 0.1) return;
            var d = (span.B - span.A) * (1 / span.Length);
            foreach (var item in items.ToList())
            {
                var a = item.Span.A - span.A;
                var b = item.Span.B - span.A;
                if (Math.Max(Math.Abs(a.X*d.Y-a.Y*d.X), Math.Abs(b.X*d.Y-b.Y*d.X)) > 0.35) continue;
                double p = a.X*d.X+a.Y*d.Y, q = b.X*d.X+b.Y*d.Y;
                double overlap = Math.Min(span.Length, Math.Max(p,q)) - Math.Max(0, Math.Min(p,q));
                if (overlap < 0.85 * Math.Min(span.Length, item.Span.Length)) continue;
                if (kind == "用途待確認" || item.Kind == "雙開門" || kind == item.Kind) return;
                items.Remove(item);
            }
            var side = new XYZ(-d.Y, d.X, 0);
            var signs = radii.Where(r => (r.A - span.A).X * (r.A - span.A).X + (r.A - span.A).Y * (r.A - span.A).Y < 0.00001 ||
                (kind == "雙開門" && Math.Abs(r.A.X-span.B.X)+Math.Abs(r.A.Y-span.B.Y)<0.003))
                .Select(r => ((r.B.X-r.A.X)*side.X + (r.B.Y-r.A.Y)*side.Y)/r.Length)
                .Where(dot => Math.Abs(dot)>0.95).Select(Math.Sign).Distinct().ToList();
            items.Add(new WallInsert { Span = span, Kind = kind, SwingSide = signs.Count == 1 ? side * signs[0] : null });
        }

        internal string DefaultType(Dictionary<string, FamilySymbol> types)
        {
            if (SwingSide == null || Kind == "用途待確認") return Skip;
            return types.Where(pair => {
                var name = (pair.Value.FamilyName + " " + pair.Value.Name).ToLowerInvariant();
                bool single = new[]{"單開","单开","單扇","single"}.Any(name.Contains);
                bool dual = new[]{"雙開","双开","雙扇","double"}.Any(name.Contains);
                return single != dual && (Kind == "雙開門" ? dual : single);
            }).Select(pair => (pair.Key, width:pair.Value.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM)?.AsDouble() ?? 0))
                .Where(t=>t.width>0 && Math.Abs(t.width-Span.Length) <= Math.Min(100/304.8,Span.Length*0.12)).OrderBy(t=>Math.Abs(t.width-Span.Length)).ThenBy(t=>t.Key,StringComparer.Ordinal)
                .Select(t=>t.Key).FirstOrDefault() ?? Skip;
        }
        internal void Place(Document doc, Level level, List<Wall> walls)
        {
            var a = new XYZ(Span.A.X, Span.A.Y, level.ProjectElevation);
            var b = new XYZ(Span.B.X, Span.B.Y, level.ProjectElevation);
            var matches = new List<(Wall wall, XYZ p, XYZ q)>();
            foreach (var w in walls.Where(w => w.LevelId == level.Id))
            {
                var line = ((LocationCurve)w.Location).Curve as Line;
                if (line == null) continue;
                var origin = line.GetEndPoint(0);
                var d = line.Direction;
                double u = (a-origin).DotProduct(d), v = (b-origin).DotProduct(d);
                var p = origin + u*d; var q = origin + v*d;
                if (Math.Abs((b-a).Normalize().DotProduct(d)) < 0.999 ||
                    Math.Min(u,v) < -0.003 || Math.Max(u,v) > line.Length+0.003 ||
                    Math.Max(p.DistanceTo(a),q.DistanceTo(b)) > w.Width/2+0.03) continue;
                matches.Add((w,p,q));
            }
            if (matches.Count != 1) throw new InvalidOperationException("缺少唯一且涵蓋完整寬度的宿主牆");
            var host = matches[0];
            using var tx = new Transaction(doc,"放置門窗與開口");
            tx.Start();
            var options = tx.GetFailureHandlingOptions().SetClearAfterRollback(true).SetFailuresPreprocessor(new InsertErrors());
            tx.SetFailureHandlingOptions(options);
            double width = Symbol.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM)?.AsDouble() ?? 0;
            double height = Symbol.get_Parameter(BuiltInParameter.FAMILY_HEIGHT_PARAM)?.AsDouble() ?? 0;
            var center = (host.p + host.q)/2;
            var hostLine = ((LocationCurve)host.wall.Location).Curve;
            if (width <= 0 || height <= 0) throw new InvalidOperationException("無法讀取門型寬度或高度");
            if (center.Z + height > host.wall.get_BoundingBox(null).Max.Z + 0.003)
                throw new InvalidOperationException("門頂高於宿主牆");
            if (hostLine.Length < width) throw new InvalidOperationException("宿主牆總長小於門型寬度");
            var dir = (hostLine.GetEndPoint(1)-hostLine.GetEndPoint(0)).Normalize();
            double station=(center-hostLine.GetEndPoint(0)).DotProduct(dir);
            double adjusted=Math.Max(width/2,Math.Min(station,hostLine.Length-width/2));
            if (Math.Abs(adjusted-station)>Math.Abs(width-Span.Length)/2+0.003)
                throw new InvalidOperationException("門型在 CAD 位置超出牆端");
            center += dir*(adjusted-station);
            if (!Symbol.IsActive) { Symbol.Activate(); doc.Regenerate(); }
            var instance = doc.Create.NewFamilyInstance(center,Symbol,host.wall,level,StructuralType.NonStructural);
            var sill = instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
            if (sill != null && !sill.IsReadOnly) sill.Set(0);
            doc.Regenerate();
            if (sill == null || Math.Abs(sill.AsDouble()) > 0.003 )
                throw new InvalidOperationException("無法確認門底高或開向");
            if (SwingSide != null && Kind != "用途待確認")
            {
            var latch = (host.q-host.p).Normalize();
            if (instance.FacingOrientation.DotProduct(SwingSide)<0 && instance.CanFlipFacing) instance.flipFacing();
            if (Kind == "單開門" && instance.HandOrientation.DotProduct(latch)<0 && instance.CanFlipHand) instance.flipHand();
            doc.Regenerate();
            if (instance.FacingOrientation.DotProduct(SwingSide)<0.95 ||
                (Kind == "單開門" && instance.HandOrientation.DotProduct(latch)<0.95))
                throw new InvalidOperationException("門族無法對齊 CAD 開向");
            }
            if (tx.Commit()!=TransactionStatus.Committed) throw new InvalidOperationException("Revit 未提交放置");
        }
        private sealed class InsertErrors : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a) => a.GetFailureMessages().Any(f=>f.GetSeverity()>=FailureSeverity.Error)
                ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}


