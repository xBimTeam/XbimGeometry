namespace Xbim.Geometry.GeomService.Tests;

public class VersionAlignmentTest
{
    [Fact]
    public void VersionIsAlignedToDependency()
    {
        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        while (baseDir != null && !File.Exists(Path.Combine(baseDir.FullName, "Directory.Build.props")))
        {
            baseDir = baseDir.Parent;
        }

        Assert.NotNull(baseDir);

        var propsPath = Path.Combine(baseDir.FullName, "Directory.Build.props");
        var csprojPath = Path.Combine(baseDir.FullName, "Xbim.Geometry.GeomService", "Xbim.Geometry.GeomService.csproj");

        Assert.True(File.Exists(propsPath));
        Assert.True(File.Exists(csprojPath));

        var propsDoc = System.Xml.Linq.XDocument.Load(propsPath);
        var version = propsDoc.Descendants("Version").FirstOrDefault()?.Value;
        
        Assert.NotNull(version);

        var csprojDoc = System.Xml.Linq.XDocument.Load(csprojPath);
        var packageRef = csprojDoc.Descendants("PackageReference")
            .FirstOrDefault(e => e.Attribute("Include")?.Value == "Xbim.ModelGeometry.Scene");
        
        Assert.NotNull(packageRef);
        
        var packageVersion = packageRef.Attribute("Version")?.Value;
        
        Assert.Equal(packageVersion, version);    }
}
