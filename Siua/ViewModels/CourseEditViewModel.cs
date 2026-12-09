using System;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Siua.Common;
using Siua.Services;

namespace Siua.ViewModels;

/// <summary>管理当前平台的课程地址列表及课程显示名称。</summary>
public partial class CourseEditViewModel : ViewModelBase
{
    private readonly ToastService? _toastService;
    public Action? RequestClose;
    public string[] Platforms { get; } = [LearningPlatformCatalog.XueXiTong, LearningPlatformCatalog.ZhiHuiShu];
    public ObservableCollection<CourseChoice> CourseItems { get; } = [];
    private bool _syncingSelection;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveSelectedAliasCommand))]
    private string? _selectedCourse;

    [ObservableProperty]
    private CourseChoice? _selectedCourseItem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCourseCommand))]
    [NotifyPropertyChangedFor(nameof(CourseValidationMessage))]
    [NotifyPropertyChangedFor(nameof(IsCourseInputError))]
    private string? _newCourse;

    [ObservableProperty]
    private string _newCourseAlias = string.Empty;

    [ObservableProperty]
    private GlobalSettings _settings;
    private ObservableCollection<string> _observedCourses;

    public CourseEditViewModel(GlobalSettings globalSettings, ToastService? toastService = null)
    {
        _settings = globalSettings;
        _toastService = toastService;
        _observedCourses = Settings.Courses;
        _observedCourses.CollectionChanged += OnCoursesChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        Settings.CourseAliasesChanged += RefreshCourseItems;
        RefreshCourseItems();
    }

    public string CourseValidationMessage
    {
        get
        {
            var course = NewCourse?.Trim();
            if (string.IsNullOrWhiteSpace(course))
                return "请输入进入课程后的完整 HTTP(S) 地址";
            if (!LearningPlatformCatalog.TryValidateCourseUrl(
                    Settings.CurrentPlatform, course, out var normalized, out var errorMessage))
                return errorMessage;
            return Settings.Courses.Any(existing =>
                string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase))
                ? "该课程地址已存在（可在右侧保存名称）"
                : $"地址将保存到「{Settings.CurrentPlatform}」课程列表";
        }
    }

    public bool IsCourseInputError
    {
        get
        {
            var course = NewCourse?.Trim();
            if (string.IsNullOrWhiteSpace(course))
                return false;
            if (!LearningPlatformCatalog.TryValidateCourseUrl(
                    Settings.CurrentPlatform, course, out var normalized, out _))
                return true;
            return Settings.Courses.Any(existing =>
                string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase));
        }
    }

    partial void OnSelectedCourseItemChanged(CourseChoice? value)
    {
        if (_syncingSelection)
            return;

        _syncingSelection = true;
        try
        {
            SelectedCourse = value?.Url;
            NewCourseAlias = value?.Alias ?? string.Empty;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    partial void OnSelectedCourseChanged(string? value)
    {
        if (value is not null)
            NewCourse = value;

        if (!_syncingSelection)
        {
            _syncingSelection = true;
            try
            {
                SelectedCourseItem = CourseItems.FirstOrDefault(item => string.Equals(item.Url, value, StringComparison.Ordinal));
                NewCourseAlias = SelectedCourseItem?.Alias ?? Settings.GetCourseAlias(value) ?? string.Empty;
            }
            finally
            {
                _syncingSelection = false;
            }
        }
    }

    private bool CanAddCourse()
    {
        var course = NewCourse?.Trim();
        return !string.IsNullOrWhiteSpace(course) &&
               LearningPlatformCatalog.TryValidateCourseUrl(
                   Settings.CurrentPlatform, course, out var normalized, out _) &&
               !Settings.Courses.Any(existing =>
                   string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand(CanExecute = nameof(CanAddCourse))]
    public void AddCourse()
    {
        if (!LearningPlatformCatalog.TryValidateCourseUrl(
                Settings.CurrentPlatform, NewCourse, out var course, out _))
            return;

        Settings.Courses.Add(course);
        if (!string.IsNullOrWhiteSpace(NewCourseAlias))
            Settings.SetCourseAlias(course, NewCourseAlias);

        SelectedCourse = course;
        NewCourse = string.Empty;
        NewCourseAlias = string.Empty;
        _toastService?.Success("已添加课程");
    }

    private bool CanSaveSelectedAlias() => !string.IsNullOrWhiteSpace(SelectedCourse);

    [RelayCommand(CanExecute = nameof(CanSaveSelectedAlias))]
    private void SaveSelectedAlias()
    {
        if (string.IsNullOrWhiteSpace(SelectedCourse))
            return;

        Settings.SetCourseAlias(SelectedCourse, NewCourseAlias);
        _toastService?.Success(string.IsNullOrWhiteSpace(NewCourseAlias) ? "已清除课程别名" : "已更新课程名称");
    }

    private bool CanRemoveCourse() => SelectedCourse is not null;

    [RelayCommand(CanExecute = nameof(CanRemoveCourse))]
    public void RemoveCourse()
    {
        if (SelectedCourse is null)
            return;

        var removed = SelectedCourse;
        Settings.Courses.Remove(removed);
        SelectedCourse = null;
        NewCourse = string.Empty;
        NewCourseAlias = string.Empty;
        _toastService?.Info("已移除选中课程");
    }

    [RelayCommand]
    public void RemoveSpecificCourse(string? course)
    {
        if (string.IsNullOrWhiteSpace(course))
            return;

        Settings.Courses.Remove(course);
        if (string.Equals(SelectedCourse, course, StringComparison.Ordinal))
        {
            SelectedCourse = null;
            NewCourse = string.Empty;
            NewCourseAlias = string.Empty;
        }
        _toastService?.Info("已移除课程");
    }

    [RelayCommand]
    private void Close() => RequestClose?.Invoke();

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(GlobalSettings.Courses))
        {
            _observedCourses.CollectionChanged -= OnCoursesChanged;
            _observedCourses = Settings.Courses;
            _observedCourses.CollectionChanged += OnCoursesChanged;
            SelectedCourse = null;
            NewCourse = string.Empty;
            NewCourseAlias = string.Empty;
            RefreshCourseItems();
        }

        if (eventArgs.PropertyName is nameof(GlobalSettings.Courses) or nameof(GlobalSettings.CurrentPlatform))
        {
            OnPropertyChanged(nameof(CourseValidationMessage));
            OnPropertyChanged(nameof(IsCourseInputError));
            AddCourseCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnCoursesChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        RefreshCourseItems();
        OnPropertyChanged(nameof(CourseValidationMessage));
        OnPropertyChanged(nameof(IsCourseInputError));
        AddCourseCommand.NotifyCanExecuteChanged();
    }

    private void RefreshCourseItems()
    {
        var currentSelectedUrl = SelectedCourse;
        _syncingSelection = true;
        try
        {
            CourseItems.Clear();
            foreach (var url in Settings.Courses)
                CourseItems.Add(new CourseChoice(url, Settings.GetCourseAlias(url)));

            SelectedCourseItem = !string.IsNullOrWhiteSpace(currentSelectedUrl)
                ? CourseItems.FirstOrDefault(item => string.Equals(item.Url, currentSelectedUrl, StringComparison.Ordinal))
                : null;
        }
        finally
        {
            _syncingSelection = false;
        }
    }
}
