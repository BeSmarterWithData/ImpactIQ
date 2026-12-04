<p align="center">
<img width="338" height="190" alt="impact iq 16x9" src="https://github.com/user-attachments/assets/436670cb-9aec-4ae9-8a5c-ace341ff9283" />
  <br/>
<em><strong>Be smarter with every change </strong></em>
    <br/>
  <br/>
  <em>One-Click, Designed for Everyone</em>
</p>

# Impact Analysis and Governance for Power BI + Fabric

## ➡️ [Download Impact IQ - One-Click Update & Run Tool](https://github.com/BeSmarterWithData/ImpactIQ/releases/latest/download/ImpactIQ.bat)

### This all-in-one solution is designed to be run by ANYONE.
- Everything within the script is limited to your access within the Power BI and/or Fabric environment.
- All computer requirements are at the user level and do not require admin privileges.
- There are ZERO pre-reqs. The one-click solution stays updated with the latest features.
  
<p align="center">
<img width="972" height="852" alt="image" src="https://github.com/user-attachments/assets/ec7ca2fd-06c9-4463-92be-dbef48aff258" />
</p>
*Have specific Reports and/or Models downloaded you want to analyze? Don't have direct access to the Workspace but have the PBIX? Check out Impact IQ's local edition here: https://github.com/BeSmarterWithData/ImpactIQ-Local*


**Other Versions:** *[Tenant Admin Edition](https://github.com/BeSmarterWithData/ImpactIQ-TenantAdmin), [Semantic Link Labs Edition](https://github.com/BeSmarterWithData/ImpactIQ-SemanticLinkLabs), [Service Principal Edition](https://github.com/BeSmarterWithData/ImpactIQ-ServicePrincipal)*

## What It Does
This provides a quick and automated way to identify where and how specific fields, measures, and tables are used across Power BI reports down to the visual level. Explore Fabric App queries and Data Agent connections alongside your models, reports, and dataflows, giving you an all-in-one **Power BI & Fabric Governance** solution.

### Key Features:
- **Impact Analysis**: Fully understand the downstream impact of data model changes with visual-level lineage, ensuring you don’t accidentally break visuals or dashboards—even when multiple reports connect to a model in a different workspace.
- **Used and Unused Objects**: Identify which tables, columns, and measures are actively used and where. Equally as important, see what isn't used and can be safely removed from your model to save space and complexity.
- **Comprehensive Environment Overview**: Gain a clear view of your accessible Power BI and Fabric content, including models, reports, dataflows, Data Agents, Fabric Apps, connections, and gateways.
- **Backup Solution**: Automatically backs up supported models, reports, dataflows, and Fabric App definitions within your selected scope and permissions, keeping them organized for easy review.
- **Guided Experience**: Choose what to analyze, pick your backup location, and follow live progress in one window. Start with full workspaces or focus on specific reports, models, Data Agents, or Fabric Apps.
- **User-Friendly Output**: Explore the results in a Power BI Report & Model, with supporting Excel workbooks for a closer look. Review dependencies, investigate changes, and share findings with your team.

---

#### ✨ Recently Added Features

- **New Guided Desktop Experience** → Choose your backup location, sign in, and select what to analyze in one window. Follow live progress, view run details, and open your results when finished.
- **Data Agent Inventory** → See your Fabric Data Agents, their AI instructions, and connected sources in one place. Select specific agents to review alongside their connected semantic models.
- **Fabric App Model Usage & Backups** → Explore captured app queries and their model dependencies, with saved app definitions for safekeeping. Select specific apps and their connected models for a focused review.
- **Connections & Gateways** → Get a clearer picture of how your environment connects to data, with an inventory of accessible Fabric connections, gateways, and the connections used by individual items.
- **Run Against Specific Models** → Instead of scanning full workspaces, you can now select individual Models to run against. A popup lets you choose exactly which models to process - **Any connected reports across all workspaces you have access to are included automatically.**
- **Run Against Specific Reports** → You can now select individual reports to run against. A popup lets you choose exactly which reports to process - connected models are included automatically.
- **Sovereign Cloud Support** → Now supports Power BI in Government and International clouds! Choose from Public (default), Germany, USGov, China, USGovHigh, or USGovMil environments at script start.
- **Workspace Selector** → Only want to run this against 1, 2, or 10 workspaces? Search and select the workspaces you want to review, or use Select All for a broader view of your accessible environment.
- **Unused Model Objects** → Identify model fields/measures not used in any visuals, measures, calculated columns, or relationships.  
- **Broken Visuals (with Page Links)** → See all broken visuals/filters and jump directly to the impacted report page.  
- **Report-Level Measures Inventory** → Surface report-only measures with full DAX and usage details.
- **New Report Layouts & Wireframe** → See where your visuals sit on the page with a wireframe layout - thanks to @stephbruno for this feature!
  
 ---

## 🚀 Quick Start Instructions  

You’ve got **two ways** to get started:  


### 🟢 Option 1 — One-Click Update & Run Tool (Recommended)  
Always up-to-date and the easiest way to get started.  

## ➡️ [Download Impact IQ - One-Click Update & Run Tool](https://github.com/BeSmarterWithData/ImpactIQ/releases/latest/download/ImpactIQ.bat)

This automatically:  
1. Pulls the latest repo from GitHub
2. Places it into `C:\Power BI Backups`
3. Opens **Impact IQ** so you can choose your backup location and start analysis
4. Guides you through sign-in and selecting workspaces, reports, models, Data Agents, or Fabric Apps
5. Lets you open the **Power BI Governance Model** and your backup folder when finished

> 💡 **Tip:** Once downloaded, simply re-run this locally anytime to keep your **backups** and **governance details up-to-date** *and* take advantage of the **newest features**.  

> ⚠️ If security policies block the batch file, follow the manual steps below instead.


📂 **Default install and backup location:** `C:\Power BI Backups`

Choose a different backup location in Impact IQ before starting your analysis.
When analysis starts, Impact IQ also updates the governance template in that folder to read from your selected location automatically.


---

### 🟡 Option 2 — Manual Setup  

#### ✅ Step 1: Create Folder  
> Make a folder at:  `C:\Power BI Backups`  

#### ✅ Step 2: Add Files  
> Download all repo files and place them into the newly-created `C:\Power BI Backups` folder.  

#### ✅ Step 3: Run Script  
> Open PowerShell and run the Final PS Script. You can:  
> - Copy/paste the full script, or  
> - Rename `Final PS Script.txt` → `Final PS Script.ps1` and run directly  
> - The GUI also supports the renamed `.ps1` file when `Final PS Script.txt` is absent; if both exist, it uses `.txt`.
> - Keep `ImpactIQ GUI.txt` (or rename it to `ImpactIQ GUI.ps1`) in the `Config` folder; the main script opens it automatically, preferring `.txt` when both exist.
> - The required worker, `Config\Run ImpactIQ GUI.txt`, can also be renamed to `Run ImpactIQ GUI.ps1`; `.txt` takes priority when both exist.
> 
> **Start Your Analysis**: Choose your backup location and select **Start analysis**.
> - Follow the Microsoft sign-in prompts and choose your cloud environment (Public is the default).
> - Choose full workspaces or specific reports, models, Data Agents, or Fabric Apps.
> - Selection items stay on one line. Scroll horizontally for long names and details, or hover over a checkbox item to see its full text.
> - Follow live progress with details shown by default; use **Hide details** for a simpler view or **View run detail** to review the full output.
> - **Stop** keeps backups already written and hides the activity panel. Select **Start analysis** to begin a fresh run; a successful run shows the finished screen.

#### ✅ Step 4: Open the Power BI File  
> Select **Open Governance Report / Model** when finished, or open `Power BI Governance Model.pbit` in your chosen backup folder.
> → Let it refresh, then save as `.pbix`  

---

🎉 That’s it — enjoy! 🎉








---

### ℹ️ Additional Notes

> 🌐 **Sovereign Cloud Support**  
> The script now supports Power BI in Government and International cloud environments:
> - **Public** (default) - Commercial cloud
> - **Germany** - Microsoft Cloud Germany  
> - **USGov** - Azure Government (GCC)
> - **China** - Microsoft Cloud China (21Vianet)
> - **USGovHigh** - Azure Government (GCC High)
> - **USGovMil** - Azure Government (DoD)
> 
> When you run the script, you'll be prompted to select your environment (or default to Public after 120 seconds). The script automatically uses the correct API endpoints for all Power BI, Fabric, and XMLA connections.

> 🧩 **Fabric App Coverage**
> Fabric App discovery and backups use the selected cloud environment's API endpoints. Query extraction runs locally against the app's saved scripts in every environment; availability still depends on the service and your permissions. It does not capture every query an app might build while running. Missing usage is not proof that a model object is safe to remove.
> If no Fabric Apps are in scope, query extraction and dependency analysis are skipped; empty Excel sheets with the expected headers are still exported for the governance report.

> ⚙️ *PowerShell may prompt to install required modules.*  
> No admin access is needed — they install at the user level.

> 🧰 *This setup uses the portable version of Tabular Editor 2 (v2.27.2).*  
> You don't need it preinstalled. It runs locally from the folder with no differences.  
> https://github.com/TabularEditor/TabularEditor _(MIT License)_

> 🧠 *Model backups use XMLA (for PPU, Premium, Fabric).*  
> For Pro workspaces, `pbi-tools` extracts the BIM from the PBIX.  
> Includes `pbi-tools v1.2`: https://github.com/pbi-tools/pbi-tools _(AGPL 3.0 License)_

> 🚨 *Using Tabular Editor 3?*  
> Tabular Editor 2 is still included and required for this because TE3 doesn't support command line execution.
> 
> 🧩 *Model refresh error in Power BI Desktop?*  
> If you see:  
> _**"Query XXXXXX references other queries or steps..."**_
> 
> Update your Power BI Desktop privacy settings:  
> **File → Options and settings → Options → Privacy**  
> Then select either:  
> - “Combine data according to each file's Privacy Level settings”  
>   **or**  
> - “Always ignore Privacy Level settings”


---
## Features
  
---

### 1. Workspace and Power BI Environment Metadata Extraction
- Leverages Power BI REST API to gather information about Power BI workspaces, datasets, reports, report pages, and apps.
- Exports the extracted metadata into a structured Excel workbook with separate worksheets for each entity.
- You must have at least read access within workspaces. 'My Workspace' also included.
- <img width="1255" alt="image" src="https://github.com/user-attachments/assets/515ce3e5-ec56-467a-a421-9da05889eaa5">


### 2. Model Backup and Metadata Extract
- Saves exported models in a structured folder hierarchy based on workspace and dataset names.
- Leverages Tabular Editor 2 and C# to extract the metadata and output within an Excel File.
- All backups are saved with the following format: Workspace Name ~ Model Name.
- You must have edit rights on the related model. Works with all Pro, Premium-Per-User, Premium, and Fabric Capacity workspaces. 'My Workspace' also included. Both XMLA and non-XMLA models.
<img width="695" alt="image" src="https://github.com/user-attachments/assets/c3e021b8-6dfe-40c9-bfa5-b9d4471a8fa3">


### 3. Report Backup and Metadata Extract
- Backs up Power BI and Paginated Reports from Power BI workspaces, cleaning report names and determining file types (`.pbix` or `.rdl`) for export.
- Leverages Tabular Editor 2 and C# to extract the Visual Object Layer metadata and output within an Excel File (credit to @m-kovalsky for initial work on this)
- Paginated Reports are only backed up (no metadata extraction).
- All backups are saved with the following format: Workspace Name ~ Report Name.
- You must have edit rights on the related report. Works with all Pro, Premium-Per-User, Premium, and Fabric Capacity workspaces. 'My Workspace' also included.
- <img width="554" alt="image" src="https://github.com/user-attachments/assets/cf88aac7-6f32-445a-96c7-6bc36fcab9aa">


### 4. Dataflow Backup and Metadata Extract
- Extracts dataflows from Power BI workspaces, formatting and organizing their contents, including query details.
- Leverages PowerShell to parse and extract the metadata and output within an Excel File.
- All backups are saved with the following format: Workspace Name ~ Dataflow Name.
- Must have edit rights on the related dataflow. 'Ownership' of the Dataflow is not required. Works with all Pro, Premium Capacity, Fabric Capacity workspaces. 'My Workspace' also included.
- <img width="542" alt="image" src="https://github.com/user-attachments/assets/67e83016-4bc7-4cf5-8d94-1a9779aad6d8">

### 5. Model Connection Details Metadata Extract
- Leverages Power BI REST API to gather all model connection details.
- Exports the extracted metadata into the same structured excel workbook as the Power BI Environment Information Extract
- You must have read permissions on the related model.

### 6. Model Refresh History Metadata Extract
- Leverages Power BI REST API to gather all model refresh history (limited to the same history shown in the Service).
- Exports the extracted metadata into the same structured excel workbook as the Power BI Environment Detail Extract
- You must have read permissions on the related model.

### 7. Model Refresh Schedule Metadata Extract
- Leverages Power BI REST API to gather all model refresh schedule settings including enabled status, time zone, schedule days, and times.
- Exports the extracted metadata into the same structured excel workbook as the Power BI Environment Detail Extract
- You must have read permissions on the related model.

### 8. Dataflow Connection Details Metadata Extract
- Leverages Power BI REST API to gather all Dataflow connection details.
- Exports the extracted metadata into the same structured excel workbook as the Power BI Environment Detail Extract
- You must have read permissions on the related Dataflow.

### 9. Dataflow Refresh History Metadata Extract
- Leverages Power BI REST API to gather all Dataflow refresh history (limited to the same history shown in the Service).
- Exports the extracted metadata into the same structured excel workbook as the Power BI Environment Detail Extract
- You must have read permissions on the related Dataflow.
  
### 10. Power BI Governance Model
- Combines extracts into a Semantic Model to allow easy exploring, impact analysis, and governance of all Power BI Reports, Models, and Dataflows across all Workspaces
- Works for anyone who runs the script and has at least 1 model and report. Dataflow not required.
- Public example (limited due to no filter pane): https://app.powerbi.com/view?r=eyJrIjoiNmMxYWQ2ZTItZDM4ZS00MGM1LTlhMDQtN2I1OTMwMzI0OTg2IiwidCI6ImUyY2Y4N2QyLTYxMjktNGExYS1iZTczLTEzOGQyY2Y5OGJlMiJ9

### 11. Fabric Data Agent Inventory
- Review your Data Agents, their descriptions, AI instructions, and connected data sources.
- See source-level instructions and connections to semantic models, lakehouses, warehouses, and other supported sources.
- Exports the details into an Excel workbook. Choose specific agents to include their connected semantic models without scanning reports.

### 12. Fabric App Backup and Model Usage
- Saves accessible Fabric App definitions in organized, dated backup folders.
- Explore captured app queries, connected semantic models, and the model objects referenced by those queries in Excel.
- Standalone qualified DAX literals such as `'Flags'[On]` are inspected even when short. A matching model object still requires the app's saved model scope and model metadata.
- A query property that uses `replaceAll` with a literal table placeholder and a literal table name can add verified field references. The original query and unresolved rows are preserved; runtime substitutions are not guessed.
- `Composed query reference` rows add exact model matches from supported literal field projections or literal rows passed into a query builder. They supplement the original query text and can represent a specific application branch, not every execution.
- A function that returns its query argument after `replace`/`replaceAll` of literal placeholders contributes the DAX its fill always contains: constant templates, and helper functions whose returned array or template is unconditional. Anything inside a conditional or built from runtime values is skipped, so those rows are only the references every execution contains.
- A query that returns a whole table (`EVALUATE 'Table'`, optionally with `ORDER BY`) also gets any `Table[Column]` or `'Table'[Column]` string the app names as a result column, because every column of that table is in the result.
- Choose specific apps and their connected models for a focused review. API requests use your selected cloud environment, and saved app scripts are parsed locally.

### 13. Fabric Connections and Gateways
- Review accessible Fabric connections and gateways alongside your workspace inventory.
- See which connections individual Fabric items use to better understand how content reaches its data sources.
- Exports the details into the environment Excel workbook, subject to your access permissions.

## Special Notes
- Follow any additional Microsoft sign-in prompts during longer runs. Use **View run detail** to review progress or investigate items that need attention.
- Use the on-screen selectors to limit your analysis to the workspaces or individual items you need. Data Agent and Fabric App modes include their connected semantic models, without scanning reports.
- For the best user experience, the final Power BI Governance Model output is **from the perspective of the Report**. This means that when looking at a Workspace where Reports have the Model sitting in a different Workspace (i.e. multiple reports connected to a model in a different workspace), the Model detail will still be viewable. This ensures you get a comprehensive view of any report. This does not work both ways - when viewing a Workspace with only Models and no Reports, it will only show the Model detail since there are no Reports within that Workspace. If you do not want this perspective and prefer that Model detail only show in the Workspaces they are in, then set the All-Pages filter "Model in Workspace Flag" to TRUE.
- For backing up Reports & extracting the metadata, this mirrors what you can do at powerbi.com. This means that if you cannot download the report online, then the script will also not be able to download it. For Models, this works differently and if it's within a Premium, PPU, or Fabric capacity, even XMLA-only models can be backed up and extracted by leveraging the XMLA endpoint connection.

## Screenshots of Final Output
..
..

<img width="1235" alt="image" src="https://github.com/user-attachments/assets/805d3145-8290-4d84-8da2-bb27529bb050">
<img width="1259" alt="image" src="https://github.com/user-attachments/assets/54212360-8d0f-44c5-9337-db2cdd0fb5ee">
<img width="1240" alt="image" src="https://github.com/user-attachments/assets/488fc303-a9fa-4d4e-b0ce-c827fb440e83">
<img width="1259" alt="image" src="https://github.com/user-attachments/assets/9280e350-8714-40e5-8e09-d1de07faf5f5">
<img width="1221" alt="image" src="https://github.com/user-attachments/assets/e120c1bb-b52a-4197-aeb3-2a6ddbb67a9f">
<img width="1221" alt="image" src="https://github.com/user-attachments/assets/c9f5331d-8976-4f66-be76-5628e38e8d0f">
<img width="1241" alt="image" src="https://github.com/user-attachments/assets/9d814034-494d-478b-b231-f759d7eebeab">
