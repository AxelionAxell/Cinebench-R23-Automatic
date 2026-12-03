// WPF projects drop System.IO from implicit usings (it clashes with System.Windows.Shapes.Path); Core never uses Shapes.
global using System.IO;
global using Path = System.IO.Path;
