# R8 rules for the MyDock phone app: keep the app as written, shrink the QR library to what it uses.
-keep class com.mydock.panel.** { *; }
-keepattributes *Annotation*,Signature,InnerClasses,EnclosingMethod
-dontobfuscate
-dontwarn **
