<?xml version="1.0" encoding="UTF-8"?>
<!--
  Transform XSL untuk Heat: menghapus Component yang berisi File
  WorkPulseService.exe ATAU WorkPulseAgent.exe dari output heat — BESERTA
  ComponentRef yang menunjuk ke komponen itu.

  Alasan: kedua exe itu KeyPath di komponen hand-authored — Service di
  Service.wxs, Agent di Agent.wxs — dan satu file tidak boleh terdaftar
  di dua komponen (duplikat KeyPath).

  ComponentRef WAJIB ikut dihapus: bila hanya Component yang dihapus
  sementara ComponentRef-nya tertinggal di ComponentGroup, linker gagal
  dengan WIX0094 (run 52121140655).

  Dipakai via item HarvestDirectory di WorkPulse.wixproj
  (metadata Transforms), untuk KEDUA harvest (ServiceFiles memakai
  INSTALLFOLDER, AgentFiles memakai AgentFolder). Di WiX v4/v5 TIDAK ADA
  subcommand `wix heat` — jangan kembalikan langkah heat CLI.
-->
<xsl:stylesheet version="1.0"
    xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
    xmlns:wix="http://wixtoolset.org/schemas/v4/wxs"
    xmlns:msxsl="urn:schemas-microsoft-com:xslt"
    exclude-result-prefixes="msxsl">
  <xsl:output method="xml" indent="yes" />
  <xsl:strip-space elements="*" />

  <!-- Identity transform: salin semuanya apa adanya ... -->
  <xsl:template match="@*|node()">
    <xsl:copy>
      <xsl:apply-templates select="@*|node()" />
    </xsl:copy>
  </xsl:template>

  <!-- ... kecuali Component yang berisi File exe Service atau Agent:
       hapus komponen itu seluruhnya dari output. -->
  <xsl:template match="wix:Component[wix:File[contains(@Source, 'WorkPulseService.exe') or contains(@Source, 'WorkPulseAgent.exe') or contains(@Source, 'appsettings.json')]]" />

  <!-- ... dan ComponentRef yang menunjuk ke komponen exe yang dihapus:
       hapus juga, kalau tidak linker gagal WIX0094. -->
  <xsl:template match="wix:ComponentRef[@Id = //wix:Component[wix:File[contains(@Source, 'WorkPulseService.exe') or contains(@Source, 'WorkPulseAgent.exe') or contains(@Source, 'appsettings.json')]]/@Id]" />
</xsl:stylesheet>
