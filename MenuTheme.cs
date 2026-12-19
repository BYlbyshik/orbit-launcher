using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace Orbit;

static class MenuTheme
{
    static readonly HashSet<ContextMenu> OpenMenus = new();
    static bool registered;
    public static bool IsMenuOpen
    {
        get
        {
            OpenMenus.RemoveWhere(menu => !menu.IsOpen);
            return OpenMenus.Count > 0;
        }
    }

    public static void Install(Application app)
    {
        app.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse("""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Style TargetType="ContextMenu">
                <Setter Property="Foreground" Value="#F1F4FF"/>
                <Setter Property="FontFamily" Value="Segoe UI Variable, Segoe UI"/>
                <Setter Property="FontSize" Value="13"/>
                <Setter Property="MinWidth" Value="204"/>
                <Setter Property="MaxWidth" Value="440"/>
                <Setter Property="HasDropShadow" Value="False"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="ContextMenu">
                      <Border Background="#FC20283F" BorderBrush="#7489A8" BorderThickness="1" CornerRadius="13" Padding="5">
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
                <Setter Property="Foreground" Value="#F1F4FF"/>
                <Setter Property="FontSize" Value="12"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="ToolTip">
                      <Border Background="#EE20283F" BorderBrush="#637998" BorderThickness="1" CornerRadius="8" Padding="9,5">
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
                      <Border Height="1" Background="#547585A8" Margin="9,4"/>
                    </ControlTemplate>
                  </Setter.Value>
                </Setter>
              </Style>
              <Style TargetType="MenuItem">
                <Setter Property="Foreground" Value="#F1F4FF"/>
                <Setter Property="FontSize" Value="13"/>
                <Setter Property="MinHeight" Value="30"/>
                <Setter Property="Template">
                  <Setter.Value>
                    <ControlTemplate TargetType="MenuItem">
                      <Grid>
                        <Border x:Name="Surface" Background="Transparent" CornerRadius="8" Padding="11,6">
                          <DockPanel>
                            <TextBlock x:Name="Arrow" DockPanel.Dock="Right" Margin="14,0,0,0" Text="›"
                                       Foreground="#A5B6D7" Visibility="Collapsed"/>
                            <ContentPresenter ContentSource="Header" RecognizesAccessKey="True"
                                              VerticalAlignment="Center"/>
                          </DockPanel>
                        </Border>
                        <Popup x:Name="PART_Popup" Placement="Right" PlacementTarget="{Binding ElementName=Surface}"
                               HorizontalOffset="0" AllowsTransparency="True" Focusable="False"
                               IsOpen="{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}">
                          <Border Background="#FC20283F" BorderBrush="#7489A8" BorderThickness="1"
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
                          <Setter TargetName="Surface" Property="Background" Value="#465E86"/>
                        </Trigger>
                        <Trigger Property="IsSubmenuOpen" Value="True">
                          <Setter TargetName="Surface" Property="Background" Value="#3D5274"/>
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
            new RoutedEventHandler((sender, _) => OpenMenus.Remove((ContextMenu)sender)));
    }
}
