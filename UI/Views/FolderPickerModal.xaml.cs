using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ProfileShift.Core;
using ProfileShift.Utilities;

namespace ProfileShift.UI.Views
{
    public enum FolderNodeType
    {
        UserRoot,
        C_RootGroup,
        TopLevelFolder,
        SubFolder,
        Placeholder
    }

    public class FolderNode : INotifyPropertyChanged
    {
        private string _name = string.Empty;
        private string _fullPath = string.Empty;
        private bool? _isChecked = true;
        private bool _isExpanded = false;
        private string _displayIcon = "📁";
        private FolderNodeType _nodeType = FolderNodeType.SubFolder;
        private string _ownerUsername = string.Empty;

        public bool ChildrenLoaded { get; set; } = false;
        public Func<FolderNode, Task>? ExpandLoader { get; set; }

        public FolderNode? Parent { get; set; }
        public ObservableCollection<FolderNode> Children { get; set; } = new ObservableCollection<FolderNode>();

        public string Name
        {
            get => _name;
            set { _name = value; OnPropertyChanged(nameof(Name)); }
        }

        public string FullPath
        {
            get => _fullPath;
            set { _fullPath = value; OnPropertyChanged(nameof(FullPath)); }
        }

        public string DisplayIcon
        {
            get => _displayIcon;
            set { _displayIcon = value; OnPropertyChanged(nameof(DisplayIcon)); }
        }

        public FolderNodeType NodeType
        {
            get => _nodeType;
            set { _nodeType = value; OnPropertyChanged(nameof(NodeType)); }
        }

        public string OwnerUsername
        {
            get => _ownerUsername;
            set { _ownerUsername = value; OnPropertyChanged(nameof(OwnerUsername)); }
        }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded != value)
                {
                    _isExpanded = value;
                    OnPropertyChanged(nameof(IsExpanded));
                    if (_isExpanded && !ChildrenLoaded && ExpandLoader != null)
                    {
                        _ = ExpandLoader(this);
                    }
                }
            }
        }

        public bool? IsChecked
        {
            get => _isChecked;
            set => SetIsChecked(value, true, true);
        }

        public void SetIsChecked(bool? value, bool updateChildren, bool updateParent)
        {
            if (_isChecked == value) return;

            _isChecked = value;
            OnPropertyChanged(nameof(IsChecked));

            if (updateChildren && _isChecked.HasValue)
            {
                foreach (var child in Children)
                {
                    if (child.NodeType == FolderNodeType.Placeholder) continue;
                    child.SetIsChecked(_isChecked, true, false);
                }
            }

            if (updateParent && Parent != null)
            {
                Parent.VerifyCheckState();
            }
        }

        public void VerifyCheckState()
        {
            var realChildren = Children.Where(c => c.NodeType != FolderNodeType.Placeholder).ToList();
            if (realChildren.Count == 0) return;

            bool allTrue = true;
            bool allFalse = true;

            foreach (var child in realChildren)
            {
                if (child.IsChecked == true)
                    allFalse = false;
                else if (child.IsChecked == false)
                    allTrue = false;
                else
                {
                    allTrue = false;
                    allFalse = false;
                    break;
                }
            }

            bool? newState = allTrue ? true : (allFalse ? false : (bool?)null);
            if (_isChecked != newState)
            {
                _isChecked = newState;
                OnPropertyChanged(nameof(IsChecked));
                Parent?.VerifyCheckState();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string propName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
    }

    public partial class FolderPickerModal : Window
    {
        public Dictionary<string, List<string>> UserFoldersMap { get; private set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<string>> UserExcludedFoldersMap { get; private set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        public List<string> SelectedRootFolders { get; private set; } = new List<string>();
        public List<string> ExcludedRootFolders { get; private set; } = new List<string>();
        public List<string> SelectedFolderPaths { get; private set; } = new List<string>();

        private readonly ObservableCollection<FolderNode> _rootNodes = new ObservableCollection<FolderNode>();
        private readonly string? _destinationFolder;
        private readonly Dictionary<string, List<string>>? _initialUserExcluded;
        private readonly List<string>? _initialRootExcluded;

        public FolderPickerModal(
            List<UserProfile> selectedUsers,
            bool includeRootData,
            Dictionary<string, List<string>>? currentCustomUserFolders = null,
            Dictionary<string, List<string>>? currentCustomUserExcludedFolders = null,
            List<string>? currentCustomRootFolders = null,
            List<string>? currentCustomExcludedRootFolders = null,
            string? destinationFolder = null)
        {
            InitializeComponent();
            _destinationFolder = destinationFolder;
            _initialUserExcluded = currentCustomUserExcludedFolders;
            _initialRootExcluded = currentCustomExcludedRootFolders;

            SourceInitialized += (_, _) => DwmHelper.EnableDarkModeTitleBar(this);
            Loaded += async (_, _) => await BuildTreeAsync(selectedUsers, includeRootData, currentCustomUserFolders, currentCustomUserExcludedFolders, currentCustomRootFolders, currentCustomExcludedRootFolders);
        }

        public FolderPickerModal(List<string> initialFolderPaths)
        {
            InitializeComponent();
            SourceInitialized += (_, _) => DwmHelper.EnableDarkModeTitleBar(this);
            BuildTreeFromPaths(initialFolderPaths);
        }

        private async Task BuildTreeAsync(
            List<UserProfile> selectedUsers,
            bool includeRootData,
            Dictionary<string, List<string>>? currentCustomUserFolders,
            Dictionary<string, List<string>>? currentCustomUserExcludedFolders,
            List<string>? currentCustomRootFolders,
            List<string>? currentCustomExcludedRootFolders)
        {
            _rootNodes.Clear();

            var builtRoots = await Task.Run(() =>
            {
                var list = new List<FolderNode>();

                foreach (var user in selectedUsers)
                {
                    if (!user.IsSelected) continue;

                    var userNode = new FolderNode
                    {
                        Name = $"User: {user.Username}",
                        FullPath = user.ProfilePath,
                        DisplayIcon = "👤",
                        NodeType = FolderNodeType.UserRoot,
                        OwnerUsername = user.Username,
                        ChildrenLoaded = true,
                        IsExpanded = true
                    };

                    var standardFolders = FolderScanner.GetUserSelectableFolders(user.ProfilePath);
                    var customFoldersForUser = TryGetListCaseInsensitive(currentCustomUserFolders, user.Username);
                    var customExcludedForUser = TryGetListCaseInsensitive(currentCustomUserExcludedFolders, user.Username);

                    foreach (var folderPath in standardFolders)
                    {
                        if (!Directory.Exists(folderPath)) continue;

                        bool topIncluded = customFoldersForUser == null || customFoldersForUser.Contains(folderPath, StringComparer.OrdinalIgnoreCase);
                        var folderNode = CreateLazyFolderNode(folderPath, user.Username, FolderNodeType.TopLevelFolder, topIncluded, customExcludedForUser);
                        folderNode.Parent = userNode;
                        // Pre-populate immediate subfolders asynchronously during build
                        PopulateDirectSubfoldersSync(folderNode, customExcludedForUser);
                        userNode.Children.Add(folderNode);
                    }

                    userNode.VerifyCheckState();
                    list.Add(userNode);
                }

                if (includeRootData)
                {
                    var rootFolders = FolderScanner.GetRootDriveFolders(_destinationFolder);
                    if (rootFolders.Count > 0)
                    {
                        string sysDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                        var rootGroupNode = new FolderNode
                        {
                            Name = $"{sysDrive.TrimEnd('\\')} Root Folders",
                            FullPath = sysDrive,
                            DisplayIcon = "💾",
                            NodeType = FolderNodeType.C_RootGroup,
                            ChildrenLoaded = true,
                            IsExpanded = true
                        };

                        foreach (var rf in rootFolders)
                        {
                            if (!Directory.Exists(rf)) continue;

                            bool rfIncluded = currentCustomRootFolders == null || currentCustomRootFolders.Contains(rf, StringComparer.OrdinalIgnoreCase);
                            var rfNode = CreateLazyFolderNode(rf, string.Empty, FolderNodeType.TopLevelFolder, rfIncluded, currentCustomExcludedRootFolders);
                            rfNode.Parent = rootGroupNode;
                            PopulateDirectSubfoldersSync(rfNode, currentCustomExcludedRootFolders);
                            rootGroupNode.Children.Add(rfNode);
                        }

                        rootGroupNode.VerifyCheckState();
                        list.Add(rootGroupNode);
                    }
                }

                return list;
            });

            foreach (var r in builtRoots) _rootNodes.Add(r);
            TvFolders.ItemsSource = _rootNodes;
        }

        private void BuildTreeFromPaths(List<string> initialFolderPaths)
        {
            _rootNodes.Clear();
            foreach (var path in initialFolderPaths)
            {
                if (Directory.Exists(path))
                {
                    var node = CreateLazyFolderNode(path, string.Empty, FolderNodeType.TopLevelFolder, true, null);
                    PopulateDirectSubfoldersSync(node, null);
                    _rootNodes.Add(node);
                }
            }
            TvFolders.ItemsSource = _rootNodes;
        }

        private FolderNode CreateLazyFolderNode(
            string path,
            string username,
            FolderNodeType nodeType,
            bool initialChecked,
            List<string>? excludedPaths)
        {
            string displayName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(displayName)) displayName = path;

            bool isExplicitlyExcluded = excludedPaths != null && excludedPaths.Contains(path, StringComparer.OrdinalIgnoreCase);
            bool effectiveChecked = initialChecked && !isExplicitlyExcluded;

            var node = new FolderNode
            {
                Name = displayName,
                FullPath = path,
                DisplayIcon = "📁",
                NodeType = nodeType,
                OwnerUsername = username,
                ExpandLoader = LoadChildrenAsync
            };
            node.SetIsChecked(effectiveChecked, false, false);

            // If a descendant path is explicitly excluded, check if any excluded path sits inside this directory
            if (effectiveChecked && HasDescendantExclusion(path, excludedPaths))
            {
                node.SetIsChecked(null, false, false);
            }

            if (HasAnyValidSubdirectory(path))
            {
                node.Children.Add(new FolderNode
                {
                    Name = "Loading...",
                    DisplayIcon = "⏳",
                    NodeType = FolderNodeType.Placeholder,
                    Parent = node
                });
            }
            else
            {
                node.ChildrenLoaded = true;
            }

            return node;
        }

        private async Task LoadChildrenAsync(FolderNode parentNode)
        {
            if (parentNode.ChildrenLoaded) return;
            parentNode.ChildrenLoaded = true;

            var excludedList = string.IsNullOrEmpty(parentNode.OwnerUsername)
                ? _initialRootExcluded
                : TryGetListCaseInsensitive(_initialUserExcluded, parentNode.OwnerUsername);

            await Task.Run(() =>
            {
                var children = BuildDirectSubfolderNodes(parentNode, excludedList);
                Dispatcher.Invoke(() =>
                {
                    parentNode.Children.Clear();
                    foreach (var child in children)
                        parentNode.Children.Add(child);
                    parentNode.VerifyCheckState();
                });
            });
        }

        private void PopulateDirectSubfoldersSync(FolderNode parentNode, List<string>? excludedPaths)
        {
            parentNode.ChildrenLoaded = true;
            var children = BuildDirectSubfolderNodes(parentNode, excludedPaths);
            parentNode.Children.Clear();
            foreach (var child in children)
                parentNode.Children.Add(child);
            parentNode.VerifyCheckState();
        }

        private List<FolderNode> BuildDirectSubfolderNodes(FolderNode parentNode, List<string>? excludedPaths)
        {
            var result = new List<FolderNode>();
            try
            {
                var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var sub in Directory.EnumerateDirectories(parentNode.FullPath, "*", opts).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (ExclusionFilter.ShouldExcludeDirectory(sub)) continue;
                    if (!string.IsNullOrWhiteSpace(_destinationFolder) && ExclusionFilter.IsSameOrSubdirectory(sub, _destinationFolder)) continue;

                    bool parentChecked = parentNode.IsChecked != false;
                    var childNode = CreateLazyFolderNode(sub, parentNode.OwnerUsername, FolderNodeType.SubFolder, parentChecked, excludedPaths);
                    childNode.Parent = parentNode;
                    result.Add(childNode);
                }
            }
            catch { }
            return result;
        }

        private bool HasAnyValidSubdirectory(string path)
        {
            try
            {
                var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                return Directory.EnumerateDirectories(path, "*", opts)
                    .Any(sub => !ExclusionFilter.ShouldExcludeDirectory(sub));
            }
            catch
            {
                return false;
            }
        }

        private static bool HasDescendantExclusion(string parentPath, List<string>? excludedPaths)
        {
            if (excludedPaths == null || excludedPaths.Count == 0) return false;
            foreach (var excl in excludedPaths)
            {
                if (!string.Equals(parentPath, excl, StringComparison.OrdinalIgnoreCase) &&
                    ExclusionFilter.IsSameOrSubdirectory(parentPath, excl))
                {
                    return true;
                }
            }
            return false;
        }

        private static List<string>? TryGetListCaseInsensitive(Dictionary<string, List<string>>? dict, string key)
        {
            if (dict == null) return null;
            if (dict.TryGetValue(key, out var list)) return list;
            foreach (var kvp in dict)
            {
                if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
                    return kvp.Value;
            }
            return null;
        }

        private void BtnSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var root in _rootNodes)
                root.SetIsChecked(true, true, false);
        }

        private void BtnDeselectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var root in _rootNodes)
                root.SetIsChecked(false, true, false);
        }

        private async void BtnExpandAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (var root in _rootNodes)
            {
                await ExpandNodeShallowAsync(root);
            }
        }

        private async Task ExpandNodeShallowAsync(FolderNode node)
        {
            if (node.NodeType == FolderNodeType.Placeholder) return;
            node.IsExpanded = true;
            if (!node.ChildrenLoaded && node.ExpandLoader != null)
            {
                await node.ExpandLoader(node);
            }
            foreach (var child in node.Children.ToList())
            {
                if (child.NodeType == FolderNodeType.TopLevelFolder)
                {
                    child.IsExpanded = true;
                    if (!child.ChildrenLoaded && child.ExpandLoader != null)
                        await child.ExpandLoader(child);
                }
            }
        }

        private void BtnConfirm_Click(object sender, RoutedEventArgs e)
        {
            UserFoldersMap.Clear();
            UserExcludedFoldersMap.Clear();
            SelectedRootFolders.Clear();
            ExcludedRootFolders.Clear();
            SelectedFolderPaths.Clear();

            foreach (var rootNode in _rootNodes)
            {
                if (rootNode.NodeType == FolderNodeType.UserRoot)
                {
                    string username = rootNode.OwnerUsername;
                    var includedFolders = new List<string>();
                    var excludedFolders = new List<string>();
                    var priorExclusions = TryGetListCaseInsensitive(_initialUserExcluded, username);

                    foreach (var topLevel in rootNode.Children)
                    {
                        if (topLevel.IsChecked == true)
                        {
                            includedFolders.Add(topLevel.FullPath);
                            SelectedFolderPaths.Add(topLevel.FullPath);
                        }
                        else if (topLevel.IsChecked == null)
                        {
                            includedFolders.Add(topLevel.FullPath);
                            SelectedFolderPaths.Add(topLevel.FullPath);
                            CollectExcludedDescendants(topLevel, excludedFolders, priorExclusions);
                        }
                    }

                    UserFoldersMap[username] = includedFolders;
                    UserExcludedFoldersMap[username] = excludedFolders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
                else if (rootNode.NodeType == FolderNodeType.C_RootGroup)
                {
                    foreach (var topLevel in rootNode.Children)
                    {
                        if (topLevel.IsChecked == true)
                        {
                            SelectedRootFolders.Add(topLevel.FullPath);
                            SelectedFolderPaths.Add(topLevel.FullPath);
                        }
                        else if (topLevel.IsChecked == null)
                        {
                            SelectedRootFolders.Add(topLevel.FullPath);
                            SelectedFolderPaths.Add(topLevel.FullPath);
                            CollectExcludedDescendants(topLevel, ExcludedRootFolders, _initialRootExcluded);
                        }
                    }
                    ExcludedRootFolders = ExcludedRootFolders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
            }

            DialogResult = true;
            Close();
        }

        private static void CollectExcludedDescendants(FolderNode node, List<string> excludedList, List<string>? priorExclusions)
        {
            if (!node.ChildrenLoaded && priorExclusions != null)
            {
                foreach (var prior in priorExclusions)
                {
                    if (ExclusionFilter.IsSameOrSubdirectory(node.FullPath, prior))
                        excludedList.Add(prior);
                }
                return;
            }

            foreach (var child in node.Children)
            {
                if (child.NodeType == FolderNodeType.Placeholder) continue;

                if (child.IsChecked == false)
                {
                    excludedList.Add(child.FullPath);
                }
                else if (child.IsChecked == null)
                {
                    CollectExcludedDescendants(child, excludedList, priorExclusions);
                }
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }
    }
}
