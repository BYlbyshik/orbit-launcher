using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace Orbit;

static class MenuTheme
{
    static readonly HashSet<ContextMenu> OpenMenus = new();
    static bool registered;
    internal static event Action? MenuClosed;
    public static bool IsMenuOpen
    {
        get
        {
            OpenMenus.RemoveWhere(menu => !menu.IsOpen);
            return OpenMenus.Count > 0;
        }
    }

    static ResourceDictionary? windowsControls;

    internal static void SetWindowsControls(Application app, bool enabled)
    {
        if (!enabled)
        {
            if (windowsControls is not null) app.Resources.MergedDictionaries.Remove(windowsControls);
            return;
        }

        if (!app.Resources.MergedDictionaries.Contains(WindowsControls))
            app.Resources.MergedDictionaries.Add(WindowsControls);
    }

    internal static Style PlaybackSlider => (Style)WindowsControls[typeof(Slider)];

    static ResourceDictionary WindowsControls => windowsControls ??= (ResourceDictionary)XamlReader.Parse("""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Style TargetType="Slider">
                <Setter Property="MinHeight" Value="14"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="Slider">
                      <Grid Background="Transparent" SnapsToDevicePixels="True">
                        <Border Height="4" CornerRadius="2" Margin="6,0" Background="{DynamicResource OrbitInset}"
                                BorderBrush="{DynamicResource OrbitDivider}" BorderThickness="1"/>
                        <Track x:Name="PART_Track" IsDirectionReversed="{TemplateBinding IsDirectionReversed}">
                          <Track.DecreaseRepeatButton>
                            <RepeatButton Command="Slider.DecreaseLarge" Focusable="False">
                              <RepeatButton.Template>
                                <ControlTemplate TargetType="RepeatButton">
                                  <Grid Background="Transparent">
                                    <Border Height="4" CornerRadius="2" Background="{DynamicResource OrbitAccent}"/>
                                  </Grid>
                                </ControlTemplate>
                              </RepeatButton.Template>
                            </RepeatButton>
                          </Track.DecreaseRepeatButton>
                          <Track.Thumb>
                            <Thumb Width="14" Height="14">
                              <Thumb.Template>
                                <ControlTemplate TargetType="Thumb">
                                  <Border CornerRadius="7" Background="{DynamicResource OrbitAccent}"
                                          BorderBrush="{DynamicResource OrbitTipEdge}" BorderThickness="1"/>
                                </ControlTemplate>
                              </Thumb.Template>
                            </Thumb>
                          </Track.Thumb>
                          <Track.IncreaseRepeatButton>
                            <RepeatButton Command="Slider.IncreaseLarge" Focusable="False" Opacity="0"/>
                          </Track.IncreaseRepeatButton>
                        </Track>
                      </Grid>
                      <ControlTemplate.Triggers>
                        <Trigger Property="IsEnabled" Value="False">
                          <Setter TargetName="PART_Track" Property="Opacity" Value=".38"/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
              <Style TargetType="CheckBox">
                <Setter Property="Foreground" Value="{DynamicResource OrbitText}"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="CheckBox">
                      <DockPanel Background="Transparent">
                        <Border x:Name="Box" DockPanel.Dock="Left" Width="16" Height="16" CornerRadius="4"
                                Margin="0,0,7,0" VerticalAlignment="Center" BorderThickness="1"
                                BorderBrush="{DynamicResource OrbitTipEdge}" Background="{DynamicResource OrbitInset}">
                          <Path x:Name="Check" Data="M 3 7 L 6 10 L 11 4" Stroke="{DynamicResource OrbitAccent}"
                                StrokeThickness="1.8" Visibility="Collapsed"/>
                        </Border>
                        <ContentPresenter VerticalAlignment="Center" RecognizesAccessKey="True"/>
                      </DockPanel>
                      <ControlTemplate.Triggers>
                        <Trigger Property="IsChecked" Value="True">
                          <Setter TargetName="Check" Property="Visibility" Value="Visible"/>
                        </Trigger>
                        <Trigger Property="IsMouseOver" Value="True">
                          <Setter TargetName="Box" Property="BorderBrush" Value="{DynamicResource OrbitAccent}"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                          <Setter Property="Opacity" Value=".45"/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
            </ResourceDictionary>
            """);

    public static void Install(Application app)
    {
        OrbitPalette.RegisterResources(app.Resources);
        app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse("""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Style TargetType="ContextMenu">
                <Setter Property="Foreground" Value="{DynamicResource OrbitText}"/>
                <Setter Property="FontFamily" Value="Segoe UI Variable, Segoe UI"/>
                <Setter Property="FontSize" Value="13"/>
                <Setter Property="MinWidth" Value="204"/>
                <Setter Property="MaxWidth" Value="440"/>
                <Setter Property="HasDropShadow" Value="False"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="ContextMenu">
                      <Border Background="{DynamicResource OrbitMenu}" BorderBrush="{DynamicResource OrbitMenuEdge}" BorderThickness="1" CornerRadius="13" Padding="5">
                        <ScrollViewer VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled" MaxHeight="540"
                                      Focusable="False">
                          <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"
                                          KeyboardNavigation.TabNavigation="Cycle" SnapsToDevicePixels="True"/>
                        </ScrollViewer>
                      </Border>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
              <Style TargetType="ToolTip">
                <Setter Property="Foreground" Value="{DynamicResource OrbitText}"/>
                <Setter Property="FontSize" Value="12"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="ToolTip">
                      <Border Background="{DynamicResource OrbitTip}" BorderBrush="{DynamicResource OrbitTipEdge}" BorderThickness="1" CornerRadius="8" Padding="9,5">
                        <ContentPresenter/>
                      </Border>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
              <Style TargetType="Separator">
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="Separator">
                      <Border Height="1" Background="{DynamicResource OrbitDivider}" Margin="9,4"/>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
              <Style TargetType="MenuItem">
                <Setter Property="Foreground" Value="{DynamicResource OrbitText}"/>
                <Setter Property="FontSize" Value="13"/>
                <Setter Property="MinHeight" Value="30"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="MenuItem">
                      <Grid>
                        <Border x:Name="Surface" Background="Transparent" CornerRadius="8" Padding="11,6">
                          <DockPanel>
                            <TextBlock x:Name="Arrow" DockPanel.Dock="Right" Margin="14,0,0,0" Text="›"
                                       Foreground="{DynamicResource OrbitMenuArrow}" Visibility="Collapsed"/>
                            <ContentPresenter ContentSource="Header" RecognizesAccessKey="True"
                                              VerticalAlignment="Center"/>
                          </DockPanel>
                        </Border>
                        <Popup x:Name="PART_Popup" Placement="Right" PlacementTarget="{Binding ElementName=Surface}"
                               HorizontalOffset="0" AllowsTransparency="True" Focusable="False"
                               IsOpen="{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}">
                          <Border Background="{DynamicResource OrbitMenu}" BorderBrush="{DynamicResource OrbitMenuEdge}" BorderThickness="1"
                                  CornerRadius="12" Padding="5" MinWidth="155">
                            <ScrollViewer MaxHeight="520" VerticalScrollBarVisibility="Auto"
                                          HorizontalScrollBarVisibility="Disabled" Focusable="False">
                              <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle"
                                              KeyboardNavigation.TabNavigation="Cycle"/>
                            </ScrollViewer>
                          </Border>
                        </Popup>
                      </Grid>
                      <ControlTemplate.Triggers>
                        <Trigger Property="HasItems" Value="True">
                          <Setter TargetName="Arrow" Property="Visibility" Value="Visible"/>
                        </Trigger>
                        <Trigger Property="IsHighlighted" Value="True">
                          <Setter TargetName="Surface" Property="Background" Value="{DynamicResource OrbitMenuHover}"/>
                        </Trigger>
                        <Trigger Property="IsSubmenuOpen" Value="True">
                          <Setter TargetName="Surface" Property="Background" Value="{DynamicResource OrbitSubmenu}"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                          <Setter TargetName="Surface" Property="Opacity" Value=".42"/>
                        </Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
            </ResourceDictionary>
            """));

        if (registered) return;
        registered = true;
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
            new RoutedEventHandler((sender, _) => OpenMenus.Add((ContextMenu)sender)));
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                OpenMenus.Remove((ContextMenu)sender);
                MenuClosed?.Invoke();
            }));
    }
}
