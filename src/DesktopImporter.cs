using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;

namespace DeskBox
{
    public static class DesktopImporter
    {
        private static readonly HashSet<string> AppExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".lnk", ".exe", ".url", ".bat", ".cmd", ".ps1", ".appref-ms", ".msc"
        };

        private static readonly HashSet<string> DocExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf", ".txt", ".md",
            ".csv", ".rtf", ".odt", ".ods", ".odp", ".wps", ".et", ".dps", ".json", ".xml", ".yaml", ".yml"
        };

        private static readonly HashSet<string> MediaExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".svg", ".ico", ".psd",
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".mp3", ".wav", ".flac", ".aac", ".ogg"
        };

        public static List<FenceModel> BuildDefaultStarterFences()
        {
            List<FenceModel> autoFences = ScanDesktopIntoFences();
            if (autoFences.Count > 0)
                return autoFences;

            // If desktop is completely empty, create two welcoming sample fences
            Rect work = SystemParameters.WorkArea;
            double left = work.Left + 36;
            double top = work.Top + 36;

            FenceModel apps = new FenceModel();
            apps.Title = Loc.T("常用软件", "Apps");
            apps.AccentColor = "#60A5FA";
            apps.Left = left;
            apps.Top = top;
            apps.Width = 360;
            apps.Height = 280;
            apps.ExpandedHeight = 280;

            FenceModel portal = new FenceModel();
            portal.Title = Loc.T("桌面映射", "Desktop Portal");
            portal.AccentColor = "#34D399";
            portal.IsFolderPortal = true;
            portal.PortalPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            portal.Left = left + 380;
            portal.Top = top;
            portal.Width = 360;
            portal.Height = 280;
            portal.ExpandedHeight = 280;

            List<FenceModel> list = new List<FenceModel>();
            list.Add(apps);
            list.Add(portal);
            return list;
        }

        public static List<FenceModel> ScanDesktopIntoFences()
        {
            List<FenceItemModel> apps = new List<FenceItemModel>();
            List<FenceItemModel> docs = new List<FenceItemModel>();
            List<FenceItemModel> media = new List<FenceItemModel>();
            List<FenceItemModel> folders = new List<FenceItemModel>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Include classic system icons (This PC & Recycle Bin) at the top of Apps so first-run users
            // immediately have them right inside their glass box when native desktop icons auto-hide.
            apps.Add(new FenceItemModel("shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", Loc.T("此电脑", "This PC")));
            apps.Add(new FenceItemModel("shell:::{645FF040-5081-101B-9F08-00AA002F954E}", Loc.T("回收站", "Recycle Bin")));

            string userDesk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string publicDesk = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

            ScanDirectory(userDesk, seen, apps, docs, media, folders);
            ScanDirectory(publicDesk, seen, apps, docs, media, folders);

            List<FenceModel> result = new List<FenceModel>();
            Rect work = SystemParameters.WorkArea;
            double startX = work.Left + 56;
            double startY = work.Top + 48;
            double cardW = 456;
            double cardH = 340;
            double gap = 16;

            int col = 0;
            int row = 0;
            int maxCols = Math.Max(1, (int)((work.Width - 64) / (cardW + gap)));

            Action<string, string, List<FenceItemModel>> addGroup = delegate(string title, string accent, List<FenceItemModel> items)
            {
                if (items.Count == 0) return;
                FenceModel f = new FenceModel();
                f.Title = title;
                f.AccentColor = accent;
                f.Width = cardW;
                f.Height = cardH;
                f.ExpandedHeight = cardH;
                f.Left = startX + col * (cardW + gap);
                f.Top = startY + row * (cardH + gap);
                f.Items = items;
                result.Add(f);

                col++;
                if (col >= maxCols)
                {
                    col = 0;
                    row++;
                }
            };

            addGroup(Loc.T("常用软件", "Apps"), "#60A5FA", apps);
            addGroup(Loc.T("文档与资料", "Documents"), "#34D399", docs);
            addGroup(Loc.T("文件夹与归档", "Folders"), "#F59E0B", folders);
            addGroup(Loc.T("图片与影音", "Media"), "#A78BFA", media);

            return result;
        }

        private static void ScanDirectory(
            string dir,
            HashSet<string> seen,
            List<FenceItemModel> apps,
            List<FenceItemModel> docs,
            List<FenceItemModel> media,
            List<FenceItemModel> folders)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

            try
            {
                foreach (string subDir in Directory.GetDirectories(dir))
                {
                    DirectoryInfo di = new DirectoryInfo(subDir);
                    if ((di.Attributes & FileAttributes.Hidden) != 0 || (di.Attributes & FileAttributes.System) != 0)
                        continue;
                    if (seen.Add(subDir))
                    {
                        folders.Add(new FenceItemModel(subDir, IconService.GetFriendlyDisplayName(subDir)));
                    }
                }

                foreach (string file in Directory.GetFiles(dir))
                {
                    FileInfo fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.Hidden) != 0 || (fi.Attributes & FileAttributes.System) != 0)
                        continue;
                    if (string.Equals(fi.Name, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!seen.Add(file))
                        continue;

                    FenceItemModel item = new FenceItemModel(file, IconService.GetFriendlyDisplayName(file));
                    string ext = fi.Extension ?? "";

                    if (AppExts.Contains(ext))
                        apps.Add(item);
                    else if (DocExts.Contains(ext))
                        docs.Add(item);
                    else if (MediaExts.Contains(ext))
                        media.Add(item);
                    else
                        folders.Add(item);
                }
            }
            catch
            {
                // Ignore restricted directories
            }
        }
    }
}
