using System.IO.Compression;
using System.Text;

/// <summary>Creates a small synthetic Visio package for the managed and Native AOT verifiers.</summary>
internal static class VisioPackageFixture
{
    internal static byte[] Drawing(bool macro = false, bool duplicate = false, bool dtd = false, bool duplicateIds = false,
        bool externalPage = false, bool wrongPath = false)
    {
        const string core = "http://schemas.microsoft.com/office/visio/2011/1/core";
        const string rel = "http://schemas.microsoft.com/visio/2010/relationships/";
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006/relationships";
        using var mem = new MemoryStream();
        using (var zip = new ZipArchive(mem, ZipArchiveMode.Create, true))
        {
            void Part(string name, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(xml);
            }
            Part("[Content_Types].xml", $"""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Override PartName="/visio/main.xml" ContentType="application/vnd.ms-visio.drawing.{(macro ? "macroEnabled." : "")}main+xml"/>
                </Types>
                """);
            Part("_rels/.rels", $"""<Relationships xmlns="{package}"><Relationship Id="d" Type="{rel}document" Target="visio/main.xml"/></Relationships>""");
            Part("visio/main.xml", $"""<VisioDocument xmlns="{core}"/>""");
            if (duplicate) Part("visio/MAIN.xml", "<Document/>");
            if (wrongPath) Part("../outside.xml", "no");
            if (macro) Part("visio/vbaProject.bin", "placeholder macro bytes");
            Part("visio/_rels/main.xml.rels", $"""
                <Relationships xmlns="{package}">
                   <Relationship Id="pages" Type="{rel}pages" Target="pages/list.xml"/>
                   <Relationship Id="masters" Type="{rel}masters" Target="masters/list.xml"/>
                   <Relationship Id="more" Type="{office}/hyperlink" Target="https://example.invalid/" TargetMode="External"/>
                </Relationships>
                """);
            Part("visio/masters/list.xml", $"""
                <Masters xmlns="{core}" xmlns:r="{office}">
                  <Master ID="7" NameU="Decision" Name="审核节点"><Rel r:id="rId3"/></Master>
                </Masters>
                """);
            Part("visio/masters/_rels/list.xml.rels", $"""<Relationships xmlns="{package}"><Relationship Id="rId3" Type="{rel}master" Target="shape.xml"/></Relationships>""");
            Part("visio/masters/shape.xml", $"""
                <MasterContents xmlns="{core}"><Shapes><Shape ID="8">
                  <Cell N="Width" V="2"/><Cell N="Height" V="1"/><Cell N="FillForegnd" V="#bbddee"/>
                </Shape></Shapes></MasterContents>
                """);
            Part("visio/pages/list.xml", $"""
                <Pages xmlns="{core}" xmlns:r="{office}">
                  <Page ID="0" Name="采购"><PageSheet>
                    <Cell N="PageWidth" V="10"/><Cell N="PageHeight" V="8"/>
                    <Cell N="PageScale" V="1"/><Cell N="DrawingScale" V="20"/>
                    <Section N="Layer"><Row IX="0"><Cell N="Name" V="仅显示"/><Cell N="Print" V="0"/></Row></Section>
                  </PageSheet><Rel r:id="second"/></Page>
                  <Page ID="1" Name="备用"><Rel r:id="first"/></Page>
                </Pages>
                """);
            Part("visio/pages/_rels/list.xml.rels", $"""
                <Relationships xmlns="{package}">
                   <Relationship Id="first" Type="{rel}page" Target="a.xml"/>
                   <Relationship Id="second" Type="{rel}page" Target="b.xml" {(externalPage ? "TargetMode=\"External\"" : "")}/>
                </Relationships>
                """);
            Part("visio/pages/a.xml", (dtd ? "<!DOCTYPE PageContents>" : "") + $"""<PageContents xmlns="{core}"/>""");
            Part("visio/pages/b.xml", $"""
                <PageContents xmlns="{core}">
                  <Shapes>
                    <Shape ID="11" Master="7">
                      <Cell N="PinX" V="2"/><Cell N="PinY" V="5"/><Cell N="LocPinX" V="1"/>
                      <Cell N="Width" V="2" F="GUARD(2 in)"/>
                      <Section N="Property"><Row N="数量"><Cell N="Value" V="6" F="1+5"/></Row></Section>
                      <Text>审批 <cp IX="1"/>&amp; 归档</Text>
                    </Shape>
                    <Shape ID="{(duplicateIds ? 11 : 12)}">
                      <Cell N="Width" V="2"/><Cell N="Height" V="1"/><Cell N="PinX" V="6"/><Cell N="PinY" V="5"/>
                      <Cell N="LayerMember" V="0"/><Text>检查</Text>
                    </Shape>
                    <Shape ID="13"><Text>通过</Text></Shape>
                  </Shapes>
                  <Connects>
                    <Connect FromSheet="13" FromCell="EndX" ToSheet="12" ToCell="PinX"/>
                    <Connect FromSheet="13" FromCell="BeginX" ToSheet="11" ToCell="PinX"/>
                  </Connects>
                </PageContents>
                """);
        }
        return mem.ToArray();
    }
}
